using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace MainService.Services;

// --- DTO zgodne z kontraktem usługi Storage (JSON camelCase) ---

/// <summary>Metadane węzła (plik/folder) zwracane przez GET /nodes/{id}.</summary>
public record StorageNode(
    string Id, string Name, string Kind, string Folder, string RelPath,
    long Size, string? Checksum, DateTime? CreatedAt, DateTime? ModifiedAt);

/// <summary>Wpis listy folderów GET /folders.</summary>
public record StorageFolder(string Id, string Path);

/// <summary>Pozycja płaskiej listy plików GET /files (widok „Pliki").</summary>
public record StorageFile(
    string Id, string Name, string Folder, string RelPath,
    string Category, long Size, DateTime Modified, string Ext);

/// <summary>Wynik zapisu pliku binarnego (POST /folders/{id}/files).</summary>
public record UploadResult(string Id, long Size, string? Checksum);

/// <summary>
/// Typowany klient usługi Storage (jedyny magazyn plików). Wszystkie odczyty/zapisy plików
/// usługi głównej idą przez te wywołania zamiast lokalnego dysku. Nazwy tras i pól wg kontraktu.
/// </summary>
public class StorageClient
{
    private readonly HttpClient _http;
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web);

    public StorageClient(HttpClient http) => _http = http;

    // ---- Konwencja nazw artefaktów tekstowych (zachowana z obecnej konwencji) ----
    public const string TranscriptSuffix = ".transkrypcja.txt";
    public const string SummarySuffix = ".transkrypcja.podsumowanie.txt";

    /// <summary>Czy nazwa pliku to artefakt pochodny (transkrypcja/podsumowanie) wg konwencji.</summary>
    public static bool IsDerived(string fileName) =>
        fileName.EndsWith(SummarySuffix, StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(TranscriptSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Rdzeń (NAZWA) pliku pochodnego — do sparowania z plikiem głównym; null gdy nie jest pochodny.</summary>
    public static string? ParentStem(string fileName) =>
        fileName.EndsWith(SummarySuffix, StringComparison.OrdinalIgnoreCase)
            ? fileName[..^SummarySuffix.Length]
        : fileName.EndsWith(TranscriptSuffix, StringComparison.OrdinalIgnoreCase)
            ? fileName[..^TranscriptSuffix.Length]
        : null;

    // ---- Sterowanie strukturą ----

    /// <summary>Ścieżka → id (storage-relative, z wiodącym '/'). null gdy 404.</summary>
    public async Task<string?> ResolveAsync(string path, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("resolve?path=" + Uri.EscapeDataString(path), ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        var r = await resp.Content.ReadFromJsonAsync<ResolveResp>(J, ct);
        return r?.Id;
    }

    /// <summary>Metadane węzła; null gdy 404.</summary>
    public async Task<StorageNode?> GetNodeAsync(string id, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"nodes/{id}", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<StorageNode>(J, ct);
    }

    /// <summary>Strumień zawartości pliku (GET /nodes/{id}/content). Wywołujący zamyka strumień.</summary>
    public async Task<Stream> DownloadAsync(string id, CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"nodes/{id}/content", HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStreamAsync(ct);
    }

    /// <summary>Zawartość pliku jako tekst UTF-8 (np. transkrypcja).</summary>
    public async Task<string> DownloadTextAsync(string id, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"nodes/{id}/content", ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    /// <summary>Zapis pliku binarnego do folderu (body=surowe bajty). Zwraca id/size/checksum.</summary>
    public async Task<UploadResult> UploadFileAsync(string parentId, string name, Stream content, CancellationToken ct = default)
    {
        using var body = new StreamContent(content);
        body.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        using var resp = await _http.PostAsync(
            $"folders/{parentId}/files?name=" + Uri.EscapeDataString(name), body, ct);
        resp.EnsureSuccessStatusCode();
        var r = await resp.Content.ReadFromJsonAsync<UploadResult>(J, ct);
        return r ?? throw new InvalidOperationException("Storage: pusta odpowiedź przy zapisie pliku.");
    }

    /// <summary>Zapis tekstu (body=UTF-8 text/plain). Zwraca id.</summary>
    public async Task<string> WriteTextAsync(string parentId, string name, string text, CancellationToken ct = default)
    {
        using var body = new StringContent(text, Encoding.UTF8, "text/plain");
        using var resp = await _http.PostAsync(
            $"folders/{parentId}/text?name=" + Uri.EscapeDataString(name), body, ct);
        resp.EnsureSuccessStatusCode();
        var r = await resp.Content.ReadFromJsonAsync<IdResp>(J, ct);
        return r?.Id ?? throw new InvalidOperationException("Storage: brak id przy zapisie tekstu.");
    }

    /// <summary>Utworzenie podfolderu. Zwraca id.</summary>
    public async Task<string> CreateFolderAsync(string parentId, string name, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(
            $"folders?parentId={parentId}&name=" + Uri.EscapeDataString(name), content: null, ct);
        resp.EnsureSuccessStatusCode();
        var r = await resp.Content.ReadFromJsonAsync<IdResp>(J, ct);
        return r?.Id ?? throw new InvalidOperationException("Storage: brak id przy tworzeniu folderu.");
    }

    /// <summary>Przeniesienie węzła (id zachowane). newName opcjonalny.</summary>
    public async Task MoveAsync(string id, string targetFolderId, string? newName = null, CancellationToken ct = default)
    {
        var url = $"nodes/{id}/move?targetFolderId={targetFolderId}";
        if (!string.IsNullOrEmpty(newName)) url += "&newName=" + Uri.EscapeDataString(newName);
        using var resp = await _http.PostAsync(url, content: null, ct);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>Usunięcie węzła (folder rekurencyjnie).</summary>
    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"nodes/{id}", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return;
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>Płaska lista wszystkich plików (źródło widoku „Pliki").</summary>
    public async Task<List<StorageFile>> ListFilesAsync(CancellationToken ct = default) =>
        await _http.GetFromJsonAsync<List<StorageFile>>("files", J, ct) ?? new();

    /// <summary>Lista wszystkich folderów (struktura).</summary>
    public async Task<List<StorageFolder>> ListFoldersAsync(CancellationToken ct = default) =>
        await _http.GetFromJsonAsync<List<StorageFolder>>("folders", J, ct) ?? new();

    /// <summary>Sonda żywotności usługi Storage (GET /alive).</summary>
    public async Task<bool> AliveAsync(CancellationToken ct = default)
    {
        try { using var r = await _http.GetAsync("alive", ct); return r.IsSuccessStatusCode; }
        catch { return false; }
    }

    /// <summary>
    /// Pakuje folder (rekurencyjnie) do pliku .zip w katalogu tymczasowym, pobierając zawartość
    /// WYŁĄCZNIE ze Storage (po id). Zwraca ścieżkę ZIP-a. folderId "root" = cały storage.
    /// </summary>
    public async Task<string> DownloadFolderZipAsync(string folderId, CancellationToken ct = default)
    {
        // Ścieżka folderu docelowego w konwencji pola „folder" z /files (z wiodącym '/').
        string basePath;
        if (folderId == "root")
            basePath = "/";
        else
        {
            var node = await GetNodeAsync(folderId, ct)
                ?? throw new DirectoryNotFoundException(folderId);
            basePath = "/" + node.RelPath.Trim('/');
        }
        var prefix = basePath == "/" ? "/" : basePath + "/";

        var files = (await ListFilesAsync(ct))
            .Where(f => f.Folder == basePath || f.Folder.StartsWith(prefix, StringComparison.Ordinal))
            .ToList();

        var tmp = Path.Combine(Path.GetTempPath(), "mainservice_dl_" + Guid.NewGuid().ToString("N") + ".zip");
        using (var zipStream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            foreach (var f in files)
            {
                // Nazwa wpisu = ścieżka pliku względem pakowanego folderu.
                var entryName = basePath == "/"
                    ? f.RelPath
                    : f.RelPath.Substring(Math.Min(f.RelPath.Length, basePath.Trim('/').Length + 1));
                if (string.IsNullOrEmpty(entryName)) entryName = f.Name;

                var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
                await using var es = entry.Open();
                await using var src = await DownloadAsync(f.Id, ct);
                await src.CopyToAsync(es, ct);
            }
        }
        return tmp;
    }

    private record ResolveResp(string Id, string Kind);
    private record IdResp(string Id);
}
