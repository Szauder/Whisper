using System.Security.Cryptography;
using MainService.Config;
using Microsoft.Extensions.Options;

namespace MainService.Services;

public record IngestResult(string FileId, string Checksum, long Size, string SourceName, string StoredPath);

/// <summary>
/// Odpowiednik NODE-AUDIO /files: odbiera ciężki plik bezpośrednio, waliduje i zapisuje na lokalny dysk.
/// MODE=vulnerable: typ tylko po rozszerzeniu, brak limitu rozmiaru, nazwa pliku z wejścia (path traversal).
/// MODE=hardened: magic bytes, limit rozmiaru, kanonizacja/bezpieczna nazwa.
/// </summary>
public class AudioIngestService
{
    private readonly AppOptions _app;
    private readonly ILogger<AudioIngestService> _log;
    public string IncomingDir { get; }

    public AudioIngestService(IOptions<AppOptions> app, ILogger<AudioIngestService> log)
    {
        _app = app.Value; _log = log;
        IncomingDir = Path.GetFullPath(_app.AudioIncomingPath);
        Directory.CreateDirectory(IncomingDir);
    }

    public Task<IngestResult> SaveAsync(Stream content, string sourceName, CancellationToken ct)
        => SaveAsync(content, sourceName, null, null, ct);

    /// <summary>
    /// Zapisuje strumień wejściowy, walidując wg MODE. Opcjonalnie:
    /// <paramref name="destinationDir"/> — docelowy katalog (domyślnie folder roboczy <see cref="IncomingDir"/>;
    /// wgrywanie z UI podaje tu folder trwałego storage, aby plik od razu był widoczny bez kolejkowania);
    /// <paramref name="onProgress"/> — wołany synchronicznie po każdej porcji z sumą przesłanych bajtów
    /// (źródło paska postępu wgrywania w UI).
    /// </summary>
    public async Task<IngestResult> SaveAsync(
        Stream content, string sourceName, string? destinationDir, Action<long>? onProgress, CancellationToken ct)
    {
        var ext = Path.GetExtension(sourceName).ToLowerInvariant();
        if (_app.AllowedExtensions.Length > 0 && !_app.AllowedExtensions.Contains(ext))
            throw new InvalidOperationException($"Niedozwolone rozszerzenie: {ext}");

        var fileId = Guid.NewGuid().ToString("N");

        var baseDir = string.IsNullOrWhiteSpace(destinationDir)
            ? IncomingDir
            : Path.GetFullPath(destinationDir);
        Directory.CreateDirectory(baseDir);

        string storedName;
        if (_app.ModeEnum == AppMode.Hardened)
        {
            // Bezpieczna nazwa: fileId + rozszerzenie (ignorujemy nazwę z wejścia → brak path traversal).
            storedName = fileId + ext;
        }
        else
        {
            // VULNERABLE: użyj nazwy z wejścia (umożliwia ../ i nadpisywanie).
            storedName = sourceName;
        }

        var dest = Path.GetFullPath(Path.Combine(baseDir, storedName));
        if (_app.ModeEnum == AppMode.Hardened && !dest.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Wykryto próbę path traversal.");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

        long size;
        string checksum;
        using (var sha = SHA256.Create())
        using (var fs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[81920];
            long total = 0;
            long max = (long)_app.MaxFileMb * 1024 * 1024;
            int read;
            while ((read = await content.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (_app.ModeEnum == AppMode.Hardened && total > max)
                {
                    fs.Close();
                    try { File.Delete(dest); } catch { }
                    throw new InvalidOperationException($"Plik przekracza limit {_app.MaxFileMb} MB.");
                }
                sha.TransformBlock(buffer, 0, read, null, 0);
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                onProgress?.Invoke(total);
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            size = total;
            checksum = "sha256:" + Convert.ToHexString(sha.Hash!).ToLowerInvariant();
        }

        // HARDENED: walidacja magic bytes (typ pliku po zawartości, nie po rozszerzeniu).
        if (_app.ModeEnum == AppMode.Hardened && !MagicBytesOk(dest, ext))
        {
            try { File.Delete(dest); } catch { }
            throw new InvalidOperationException("Zawartość pliku nie odpowiada rozszerzeniu (magic bytes).");
        }

        _log.LogInformation("Przyjęto plik {name} ({size} B) → {dest}", sourceName, size, dest);
        return new IngestResult(fileId, checksum, size, sourceName, dest);
    }

    private static bool MagicBytesOk(string path, string ext)
    {
        try
        {
            var b = new byte[16];
            using var fs = File.OpenRead(path);
            int n = fs.Read(b, 0, b.Length);
            if (n < 4) return false;

            bool riffWav = b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F';
            bool ogg = b[0] == 'O' && b[1] == 'g' && b[2] == 'g' && b[3] == 'S';
            bool flac = b[0] == 'f' && b[1] == 'L' && b[2] == 'a' && b[3] == 'C';
            bool id3 = b[0] == 'I' && b[1] == 'D' && b[2] == '3';
            bool mp3Sync = b[0] == 0xFF && (b[1] & 0xE0) == 0xE0;
            bool ftyp = n >= 8 && b[4] == 'f' && b[5] == 't' && b[6] == 'y' && b[7] == 'p'; // mp4/m4a

            return ext switch
            {
                ".wav" => riffWav,
                ".ogg" => ogg,
                ".flac" => flac,
                ".mp3" => id3 || mp3Sync,
                ".mp4" => ftyp,
                ".m4a" => ftyp,
                _ => true
            };
        }
        catch { return false; }
    }
}
