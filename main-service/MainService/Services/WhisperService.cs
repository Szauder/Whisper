using System.Text;
using System.Text.Json;
using MainService.Config;
using Microsoft.Extensions.Options;

namespace MainService.Services;

public record TranscriptionResult(
    string Language, double? Confidence, double DurationSec,
    string Text, List<TranscriptSegment> Segments);

public record TranscriptSegment(double Start, double End, string Text);

/// <summary>
/// Źródło transkrypcji. Dwie implementacje: lokalny <see cref="WhisperService"/> (whisper.cpp
/// w tym samym procesie) oraz <see cref="AudioProxyClient"/> (zdalna usługa NODE-AUDIO po HTTP).
/// Wybór zależy od konfiguracji <c>Nodes:AudioUrl</c> (patrz Program.cs).
/// </summary>
public interface ITranscriber
{
    Task<TranscriptionResult> TranscribeAsync(string inputPath, CancellationToken ct);
}

/// <summary>
/// Lokalny odpowiednik NODE-AUDIO: dekoduje plik przez ffmpeg do WAV 16 kHz mono i transkrybuje
/// lokalnym whisper.cpp (whisper-cli.exe), wykrywając język.
/// </summary>
public class WhisperService : ITranscriber
{
    private readonly WhisperOptions _w;
    private readonly AppOptions _app;
    private readonly ILogger<WhisperService> _log;

    public WhisperService(IOptions<WhisperOptions> w, IOptions<AppOptions> app, ILogger<WhisperService> log)
    {
        _w = w.Value; _app = app.Value; _log = log;
    }

    public async Task<TranscriptionResult> TranscribeAsync(string inputPath, CancellationToken ct)
    {
        if (!File.Exists(_w.CliPath))
            throw new FileNotFoundException($"Brak whisper-cli.exe: {_w.CliPath}");
        if (!File.Exists(_w.ModelPath))
            throw new FileNotFoundException($"Brak modelu whisper: {_w.ModelPath}");

        var tmp = Path.Combine(Path.GetTempPath(), "mainservice_whisper");
        Directory.CreateDirectory(tmp);
        var wav = Path.Combine(tmp, Guid.NewGuid().ToString("N") + ".wav");

        try
        {
            await ToWavAsync(inputPath, wav, ct);

            var outBase = Path.Combine(tmp, Guid.NewGuid().ToString("N"));
            var args = new List<string>
            {
                "-m", _w.ModelPath,
                "-f", wav,
                "-l", string.IsNullOrWhiteSpace(_w.Language) ? "auto" : _w.Language,
                "-t", _w.Threads.ToString(),
                "-oj",            // JSON z segmentami i językiem
                "-of", outBase
            };

            _log.LogInformation("whisper-cli start: {file}", Path.GetFileName(inputPath));
            var res = await ProcessRunner.RunAsync(_w.CliPath, args, timeoutSeconds: 3600, ct: ct);
            if (res.ExitCode != 0)
                throw new InvalidOperationException($"whisper-cli zakończył się kodem {res.ExitCode}: {Trim(res.StdErr)}");

            var jsonPath = outBase + ".json";
            if (!File.Exists(jsonPath))
                throw new InvalidOperationException("whisper-cli nie wygenerował pliku JSON.");

            var parsed = ParseWhisperJson(await File.ReadAllTextAsync(jsonPath, ct));
            // pewność wykrycia języka z stderr: "auto-detected language: pl (p = 0.98)"
            var conf = ParseLangConfidence(res.StdErr);
            File.Delete(jsonPath);
            return parsed with { Confidence = conf ?? parsed.Confidence };
        }
        finally
        {
            try { if (File.Exists(wav)) File.Delete(wav); } catch { /* ignore */ }
        }
    }

    private async Task ToWavAsync(string input, string wav, CancellationToken ct)
    {
        var args = new List<string>();
        // HARDENED: ogranicz ffmpeg wyłącznie do protokołu file (blokada SSRF/LFI – sekcja 13)
        if (_app.ModeEnum == AppMode.Hardened)
        {
            args.Add("-protocol_whitelist"); args.Add("file");
        }
        args.AddRange(new[]
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-i", input,
            "-ac", "1", "-ar", "16000", "-vn",
            "-f", "wav", wav
        });

        var res = await ProcessRunner.RunAsync(_w.FfmpegPath, args, timeoutSeconds: 1800, ct: ct);
        if (res.ExitCode != 0 || !File.Exists(wav))
            throw new InvalidOperationException($"ffmpeg nie zdekodował pliku: {Trim(res.StdErr)}");
    }

    private static TranscriptionResult ParseWhisperJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string lang = "";
        if (root.TryGetProperty("result", out var result) &&
            result.TryGetProperty("language", out var l))
            lang = l.GetString() ?? "";

        var sb = new StringBuilder();
        var segs = new List<TranscriptSegment>();
        double durationMs = 0;

        if (root.TryGetProperty("transcription", out var tr) && tr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tr.EnumerateArray())
            {
                var text = item.TryGetProperty("text", out var t) ? (t.GetString() ?? "") : "";
                double from = 0, to = 0;
                if (item.TryGetProperty("offsets", out var off))
                {
                    if (off.TryGetProperty("from", out var f)) from = f.GetDouble();
                    if (off.TryGetProperty("to", out var tt)) { to = tt.GetDouble(); durationMs = Math.Max(durationMs, to); }
                }
                segs.Add(new TranscriptSegment(from / 1000.0, to / 1000.0, text.Trim()));
                sb.Append(text);
            }
        }

        return new TranscriptionResult(lang, null, durationMs / 1000.0, sb.ToString().Trim(), segs);
    }

    private static double? ParseLangConfidence(string stderr)
    {
        var idx = stderr.IndexOf("p = ", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var tail = stderr[(idx + 4)..];
        var end = tail.IndexOfAny(new[] { ')', '\r', '\n', ' ' });
        if (end > 0) tail = tail[..end];
        return double.TryParse(tail, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static string Trim(string s) => s.Length > 500 ? s[..500] : s;
}
