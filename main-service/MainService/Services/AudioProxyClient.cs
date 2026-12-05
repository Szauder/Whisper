using System.Net.Http.Headers;
using System.Text.Json;
using MainService.Config;
using Microsoft.Extensions.Options;

namespace MainService.Services;

/// <summary>
/// Klient zdalnej usługi transkrypcji (proxy-audio / NODE-AUDIO). Zamiast uruchamiać whisper.cpp
/// lokalnie, wysyła plik audio po HTTP (multipart) na <c>POST {AudioUrl}/transcribe</c> i mapuje
/// odpowiedź JSON na <see cref="TranscriptionResult"/>. Dzięki temu ciężka transkrypcja może
/// działać na osobnym serwerze (wymóg architektury — dwie odrębne usługi).
/// </summary>
public class AudioProxyClient : ITranscriber
{
    private readonly HttpClient _http;
    private readonly NodesOptions _nodes;
    private readonly ILogger<AudioProxyClient> _log;

    public AudioProxyClient(HttpClient http, IOptions<NodesOptions> nodes, ILogger<AudioProxyClient> log)
    {
        _nodes = nodes.Value;
        _log = log;
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(Math.Max(30, _nodes.AudioTimeoutSeconds));
    }

    public async Task<TranscriptionResult> TranscribeAsync(string inputPath, CancellationToken ct)
    {
        if (!File.Exists(inputPath))
            throw new FileNotFoundException($"Brak pliku do transkrypcji: {inputPath}");

        var url = _nodes.AudioUrl.TrimEnd('/') + "/transcribe";
        _log.LogInformation("Transkrypcja zdalna (NODE-AUDIO {url}): {file}", url, Path.GetFileName(inputPath));

        await using var fs = File.OpenRead(inputPath);
        using var form = new MultipartFormDataContent();
        using var fileContent = new StreamContent(fs);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        // Nazwa pola "file" zgodnie z kontraktem proxy-audio (POST /transcribe).
        form.Add(fileContent, "file", Path.GetFileName(inputPath));

        using var resp = await _http.PostAsync(url, form, ct);
        var txt = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"NODE-AUDIO {(int)resp.StatusCode}: {Trim(txt)}");

        return Parse(txt);
    }

    /// <summary>Mapuje JSON TranscribeResult (OPIS §6.2) na wewnętrzny <see cref="TranscriptionResult"/>.</summary>
    private static TranscriptionResult Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string lang = GetString(root, "language") ?? "";
        double? conf = GetDouble(root, "languageConfidence");
        double dur = GetDouble(root, "durationSec") ?? 0;
        string text = GetString(root, "text") ?? "";

        var segs = new List<TranscriptSegment>();
        if (root.TryGetProperty("segments", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in arr.EnumerateArray())
            {
                segs.Add(new TranscriptSegment(
                    GetDouble(s, "start") ?? 0,
                    GetDouble(s, "end") ?? 0,
                    GetString(s, "text") ?? ""));
            }
        }

        return new TranscriptionResult(lang, conf, dur, text, segs);
    }

    private static string? GetString(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? GetDouble(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static string Trim(string s) => s.Length > 500 ? s[..500] : s;
}
