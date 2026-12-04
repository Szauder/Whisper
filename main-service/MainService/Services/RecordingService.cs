using MainService.Data;
using MainService.Messaging;
using Microsoft.EntityFrameworkCore;

namespace MainService.Services;

/// <summary>Rejestruje nagranie (po przyjęciu pliku przez NODE-AUDIO) i publikuje TranscribeJob do kolejki.</summary>
public class RecordingService
{
    private readonly AppDbContext _db;
    private readonly JobBus _bus;
    private readonly ILogger<RecordingService> _log;

    public RecordingService(AppDbContext db, JobBus bus, ILogger<RecordingService> log)
    { _db = db; _bus = bus; _log = log; }

    public async Task<Recording> RegisterAsync(IngestResult ing, string folder, string audioNode, CancellationToken ct)
    {
        var rec = new Recording
        {
            SourceName = ing.SourceName,
            FileId = ing.FileId,
            AudioNode = audioNode,
            Folder = string.IsNullOrWhiteSpace(folder) ? "/" : folder,
            Checksum = ing.Checksum,
            SizeBytes = ing.Size,
            StoredPath = ing.StoredPath
        };
        _db.Recordings.Add(rec);
        await _db.SaveChangesAsync(ct);

        var job = new Job { RecordingId = rec.Id, Status = JobStatus.Queued, Stage = JobStage.Transcribe };
        _db.Jobs.Add(job);
        await _db.SaveChangesAsync(ct);

        await _bus.PublishTranscribe(rec.Id, ct);
        _bus.NotifyChanged(rec.Id);
        _log.LogInformation("Zarejestrowano nagranie #{id}, opublikowano TranscribeJob.", rec.Id);
        return rec;
    }

    // AsNoTracking: lista służy tylko do wyświetlenia. Bez tego circuit-scoped DbContext
    // (strona Pliki) zwracałby z identity-map stare, zcache'owane statusy i nie odświeżałby
    // postępu zadań aktualizowanych przez PipelineWorker w osobnym scope.
    /// <summary>
    /// Kolejkuje transkrypcję pliku, który JUŻ znajduje się w trwałym storage (ponowna transkrypcja).
    /// Nie kopiuje pliku: szybko zapisuje nagranie+zadanie w stanie „w kolejce" i powiadamia UI,
    /// a hand-off do procesu w tle (PipelineWorker) wykonuje bez blokowania interfejsu.
    /// </summary>
    public async Task<Recording> RegisterStoredAsync(string sourceName, string folder, string storedPath, long size, CancellationToken ct)
    {
        var rec = new Recording
        {
            SourceName = sourceName,
            FileId = Guid.NewGuid().ToString("N"),
            AudioNode = "local",
            Folder = string.IsNullOrWhiteSpace(folder) ? "/" : folder,
            SizeBytes = size,
            StoredPath = storedPath
        };
        _db.Recordings.Add(rec);
        await _db.SaveChangesAsync(ct);

        var job = new Job { RecordingId = rec.Id, Status = JobStatus.Queued, Stage = JobStage.Transcribe };
        _db.Jobs.Add(job);
        await _db.SaveChangesAsync(ct);

        // 1) zadanie dodane do kolejki + odśwież UI (stan „w kolejce")
        _bus.NotifyChanged(rec.Id);
        // 2) proces w tle odczytuje zadanie (hand-off nie blokuje interfejsu)
        _ = Task.Run(() => _bus.PublishTranscribe(rec.Id).AsTask());
        _log.LogInformation("Zakolejkowano transkrypcję istniejącego pliku → nagranie #{id} ({name}).", rec.Id, sourceName);
        return rec;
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
