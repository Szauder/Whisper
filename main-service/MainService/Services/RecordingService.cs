using MainService.Data;
using MainService.Messaging;
using Microsoft.EntityFrameworkCore;

namespace MainService.Services;

/// <summary>
/// Rejestruje nagranie (plik już w Storage) i publikuje zadanie transkrypcji do kolejki
/// <c>audio.transcribe</c>. Do kolejki trafia wyłącznie id pliku audio i folderu — nigdy zawartość.
/// </summary>
public class RecordingService
{
    private readonly AppDbContext _db;
    private readonly StorageClient _storage;
    private readonly RabbitPublisher _pub;
    private readonly JobBus _bus;
    private readonly ILogger<RecordingService> _log;

    public RecordingService(AppDbContext db, StorageClient storage, RabbitPublisher pub,
        JobBus bus, ILogger<RecordingService> log)
    { _db = db; _storage = storage; _pub = pub; _bus = bus; _log = log; }

    /// <summary>
    /// Rejestruje nagranie dla pliku znajdującego się już w Storage (po uploadzie). Zapisuje id audio
    /// w <see cref="Recording.StoredPath"/>, tworzy zadanie i publikuje <c>audio.transcribe</c>.
    /// </summary>
    public async Task<Recording> RegisterAsync(string audioId, string sourceName, string folder, long size, string? checksum, CancellationToken ct)
    {
        var rec = new Recording
        {
            SourceName = sourceName,
            FileId = audioId,
            AudioNode = "storage",
            Folder = string.IsNullOrWhiteSpace(folder) ? "/" : folder,
            Checksum = checksum,
            SizeBytes = size,
            StoredPath = audioId   // StoredPath przechowuje teraz id pliku w Storage
        };
        _db.Recordings.Add(rec);
        await _db.SaveChangesAsync(ct);

        var job = new Job { RecordingId = rec.Id, Status = JobStatus.Queued, Stage = JobStage.Transcribe };
        _db.Jobs.Add(job);
        await _db.SaveChangesAsync(ct);

        await PublishTranscribeAsync(rec, ct);
        _bus.NotifyChanged(rec.Id);
        _log.LogInformation("Zarejestrowano nagranie #{id}, opublikowano audio.transcribe.", rec.Id);
        return rec;
    }

    /// <summary>
    /// Kolejkuje transkrypcję pliku, który JUŻ jest w Storage (wywołanie z widoku „Pliki"). Szybko
    /// zapisuje nagranie+zadanie w stanie „w kolejce" i powiadamia UI, a publikację do kolejki robi
    /// w tle, żeby nie blokować interfejsu (np. gdy broker chwilowo wolny).
    /// </summary>
    public async Task<Recording> RegisterStoredAsync(string sourceName, string folder, string audioId, long size, CancellationToken ct)
    {
        var rec = new Recording
        {
            SourceName = sourceName,
            FileId = audioId,
            AudioNode = "storage",
            Folder = string.IsNullOrWhiteSpace(folder) ? "/" : folder,
            SizeBytes = size,
            StoredPath = audioId
        };
        _db.Recordings.Add(rec);
        await _db.SaveChangesAsync(ct);

        var job = new Job { RecordingId = rec.Id, Status = JobStatus.Queued, Stage = JobStage.Transcribe };
        _db.Jobs.Add(job);
        await _db.SaveChangesAsync(ct);

        // 1) zadanie w kolejce + odśwież UI (stan „w kolejce")
        _bus.NotifyChanged(rec.Id);
        // 2) publikacja w tle (hand-off nie blokuje interfejsu)
        var folderPath = rec.Folder;
        var baseName = Path.GetFileNameWithoutExtension(sourceName);
        _ = Task.Run(async () =>
        {
            try
            {
                var folderId = await ResolveFolderId(folderPath);
                _pub.PublishTranscribe(rec.Id, audioId, folderId, baseName);
            }
            catch (Exception ex) { _log.LogError(ex, "Publikacja audio.transcribe dla #{id} nie powiodła się.", rec.Id); }
        });
        _log.LogInformation("Zakolejkowano transkrypcję istniejącego pliku → nagranie #{id} ({name}).", rec.Id, sourceName);
        return rec;
    }

    private async Task PublishTranscribeAsync(Recording rec, CancellationToken ct)
    {
        var folderId = await ResolveFolderId(rec.Folder, ct);
        var baseName = Path.GetFileNameWithoutExtension(rec.SourceName);
        _pub.PublishTranscribe(rec.Id, rec.StoredPath, folderId, baseName);
    }

    /// <summary>Ścieżka folderu → id w Storage. Korzeń ("/" lub puste) = "root".</summary>
    private async Task<string> ResolveFolderId(string folder, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folder) || folder == "/") return "root";
        return await _storage.ResolveAsync(folder, ct) ?? "root";
    }

    public Task<List<Recording>> ListAsync(CancellationToken ct) =>
        _db.Recordings.AsNoTracking()
           .Include(r => r.Job).Include(r => r.Transcript).Include(r => r.Summary)
           .OrderByDescending(r => r.Id).ToListAsync(ct);

    public Task<Recording?> GetAsync(int id, CancellationToken ct) =>
        _db.Recordings.Include(r => r.Job).Include(r => r.Transcript).Include(r => r.Summary)
           .FirstOrDefaultAsync(r => r.Id == id, ct);

    /// <summary>Usuwa zadanie (nagranie) z kolejki wraz z powiązaniami (Job/Transcript/Summary — kaskada).</summary>
    public async Task<bool> DeleteAsync(int id, CancellationToken ct)
    {
        var rec = await _db.Recordings
            .Include(r => r.Job).Include(r => r.Transcript).Include(r => r.Summary)
            .FirstOrDefaultAsync(r => r.Id == id, ct);
        if (rec == null) return false;
        _db.Recordings.Remove(rec);
        await _db.SaveChangesAsync(ct);
        _bus.NotifyChanged(id);
        _log.LogInformation("Usunięto zadanie/nagranie #{id} z kolejki.", id);
        return true;
    }
}
