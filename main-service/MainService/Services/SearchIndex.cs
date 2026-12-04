using MainService.Config;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace MainService.Services;

public record SearchHit(int RecordingId, string SourceName, string Folder, string Language, string Snippet, double Score);

/// <summary>
/// Szybkie wyszukiwanie semantyczne-leksykalne w wielu transkrypcjach.
/// Zamiast bazy wektorowej (Qdrant) używamy wbudowanego w SQLite indeksu pełnotekstowego FTS5
/// z rankingiem bm25 — działa od ręki, bez modelu embeddingów. Transkrypcja jest dzielona na chunki
/// (odpowiednik IndexJob → Qdrant z OPIS sekcja 9.4) i indeksowana wraz z metadanymi.
/// </summary>
public class SearchIndex
{
    private readonly string _conn;
    private readonly RagOptions _rag;

    public SearchIndex(IOptions<AppOptions> app, IOptions<RagOptions> rag)
    {
        _conn = app.Value.Database;
        _rag = rag.Value;
    }

    public void EnsureSchema()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"
CREATE VIRTUAL TABLE IF NOT EXISTS transcript_fts USING fts5(
    body,
    recordingId UNINDEXED,
    sourceName UNINDEXED,
    folder UNINDEXED,
    language UNINDEXED,
    tokenize = 'unicode61'
);";
        cmd.ExecuteNonQuery();
    }

    /// <summary>Indeksuje transkrypcję (chunki). Zwraca liczbę chunków.</summary>
    public int Index(int recordingId, string sourceName, string folder, string language, string text)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();

        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM transcript_fts WHERE recordingId = $id;";
            del.Parameters.AddWithValue("$id", recordingId);
            del.ExecuteNonQuery();
        }

        var chunks = Chunk(text, _rag.ChunkChars, _rag.ChunkOverlap);
        foreach (var chunk in chunks)
        {
            using var ins = c.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = @"INSERT INTO transcript_fts(body, recordingId, sourceName, folder, language)
                                VALUES ($b, $id, $s, $f, $l);";
            ins.Parameters.AddWithValue("$b", chunk);
            ins.Parameters.AddWithValue("$id", recordingId);
            ins.Parameters.AddWithValue("$s", sourceName);
            ins.Parameters.AddWithValue("$f", folder);
            ins.Parameters.AddWithValue("$l", language);
            ins.ExecuteNonQuery();
        }
        tx.Commit();
        return chunks.Count;
    }

    public List<SearchHit> Search(string query, int topK, string? folderFilter = null)
    {
        var hits = new List<SearchHit>();
        var match = BuildMatch(query);
        if (string.IsNullOrWhiteSpace(match)) return hits;

        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"
SELECT recordingId, sourceName, folder, language,
       snippet(transcript_fts, 0, '[[', ']]', ' … ', 18) AS snip,
       bm25(transcript_fts) AS score
FROM transcript_fts
WHERE transcript_fts MATCH $q" + (folderFilter != null ? " AND folder = $folder" : "") + @"
ORDER BY score
LIMIT $k;";
        cmd.Parameters.AddWithValue("$q", match);
        cmd.Parameters.AddWithValue("$k", topK);
        if (folderFilter != null) cmd.Parameters.AddWithValue("$folder", folderFilter);

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            hits.Add(new SearchHit(
                r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetString(4), r.IsDBNull(5) ? 0 : r.GetDouble(5)));
        }
        return hits;
    }

    public void Remove(int recordingId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM transcript_fts WHERE recordingId = $id;";
        cmd.Parameters.AddWithValue("$id", recordingId);
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_conn);
        c.Open();
        return c;
    }

    // Zamienia zapytanie użytkownika na bezpieczne wyrażenie FTS5 (każdy token jako prefiks, OR).
    private static string BuildMatch(string query)
    {
        var tokens = query.Split(new[] { ' ', '\t', '\n', '\r', ',', '.', '?', '!', ';', ':', '"', '\'' },
            StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2)
            .Select(t => "\"" + t.Replace("\"", "") + "\"*")
            .ToList();
        return string.Join(" OR ", tokens);
    }

    private static List<string> Chunk(string text, int size, int overlap)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        size = Math.Max(200, size);
        overlap = Math.Clamp(overlap, 0, size / 2);
        int pos = 0;
        while (pos < text.Length)
        {
            int len = Math.Min(size, text.Length - pos);
            list.Add(text.Substring(pos, len));
            if (pos + len >= text.Length) break;
            pos += size - overlap;
        }
        return list;
    }
}
