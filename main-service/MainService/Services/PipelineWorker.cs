using System.Threading.Channels;
using MainService.Config;
using MainService.Data;
using MainService.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MainService.Services;

/// <summary>
/// Konsument kolejek pipeline (odpowiednik NODE-AUDIO + NODE-LLM). Dla każdego etapu uruchamia
/// pulę konsumentów o rozmiarze = *Concurrency (ograniczenie "w locie" wynika z Prefetch kanału).
/// Po wykonaniu etapu publikuje następny — jak proxy publikujące wynik do usługi głównej (wymóg 4).
/// Błąd → ponowienie do MaxRetries, potem Failed (odpowiednik DLX → q.dead).
/// </summary>
public class PipelineWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly JobBus _bus;
    private readonly PipelineOptions _p;
    private readonly ILogger<PipelineWorker> _log;

    public PipelineWorker(IServiceScopeFactory scopes, JobBus bus,
        IOptions<PipelineOptions> p, ILogger<PipelineWorker> log)
    { _scopes = scopes; _bus = bus; _p = p.Value; _log = log; }

    protected override Task ExecuteAsync(CancellationToken ct)
    {
        var tasks = new List<Task>();
        for (int i = 0; i < Math.Max(1, _p.TranscribeConcurrency); i++)
            tasks.Add(Consume(_bus.Transcribe, JobStage.Transcribe, ct));
        for (int i = 0; i < Math.Max(1, _p.SummarizeConcurrency); i++)
            tasks.Add(Consume(_bus.Summarize, JobStage.Summarize, ct));
        for (int i = 0; i < Math.Max(1, _p.IndexConcurrency); i++)
            tasks.Add(Consume(_bus.Index, JobStage.Index, ct));
        return Task.WhenAll(tasks);
    }

    private async Task Consume(Channel<PipelineMessage> ch, JobStage stage, CancellationToken ct)
    {
        await foreach (var msg in ch.Reader.ReadAllAsync(ct))
        {
            try { await Handle(stage, msg, ct); }
            catch (Exception ex) { await Fail(msg, stage, ex, ct); }
        }
    }

    private async Task Handle(JobStage stage, PipelineMessage msg, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();

        var rec = await db.Recordings.Include(r => r.Job).FirstOrDefaultAsync(r => r.Id == msg.RecordingId, ct);
        if (rec?.Job == null) { _log.LogWarning("Brak nagrania/zadania #{id}", msg.RecordingId); return; }

        switch (stage)
        {
            case JobStage.Transcribe:
            {
                var whisper = sp.GetRequiredService<WhisperService>();
                var store = sp.GetRequiredService<TranscriptStore>();

                // Oznacz, że transkrypcja rzeczywiście się rozpoczęła (stan „w trakcie") — UI pokaże postęp.
                rec.Job.Status = JobStatus.Transcribing;
                Touch(rec.Job);
                await db.SaveChangesAsync(ct);
                _bus.NotifyChanged(rec.Id);

                // Usługa pomocnicza transkrybuje plik ze SWOJEGO folderu roboczego.
                var helperPath = rec.StoredPath;
                var tr = await whisper.TranscribeAsync(helperPath, ct);

                var baseName = Path.GetFileNameWithoutExtension(rec.SourceName) + "_" + rec.Id;
                var transcriptPath = store.WriteTranscript(rec.Folder, baseName, tr.Text);

                // Jeśli plik pochodzi z uploadu (folder roboczy usługi pomocniczej), usługa główna zapisuje
                // go na stałe w swoim storage i czyści plik roboczy. Jeśli natomiast transkrybujemy plik, który
                // JUŻ jest w storage (ponowna transkrypcja), nie kopiujemy ani nie usuwamy oryginału.
                var alreadyStored = IsUnder(store.Root, helperPath);
                var ext = Path.GetExtension(rec.SourceName);
                if (!alreadyStored)
                {
                    try
                    {
                        rec.StoredPath = store.StoreRecording(rec.Folder, baseName, ext, helperPath);
                        _log.LogInformation("Nagranie #{id} zapisane na stałe w storage: {path}", rec.Id, rec.StoredPath);
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning(ex, "Nie udało się zapisać nagrania #{id} w storage — zostawiam plik roboczy.", rec.Id);
                    }
                }

                db.Transcripts.Add(new Transcript
                {
                    RecordingId = rec.Id, Language = tr.Language, Confidence = tr.Confidence,
                    DurationSec = tr.DurationSec, Path = transcriptPath, Text = tr.Text
                });
                rec.Job.Status = JobStatus.Transcribed;
                rec.Job.Stage = JobStage.Summarize;
                Touch(rec.Job);
                await db.SaveChangesAsync(ct); // transkrypcja + trwałe nagranie zapisane w usłudze głównej

                // Usługa pomocnicza czyści SWÓJ folder roboczy — nie przechowuje danych dłużej niż jedno zadanie
                // (tylko dla plików z uploadu; pliku już będącego w storage nie ruszamy).
                if (!alreadyStored)
                    DeleteHelperFile(helperPath, rec.StoredPath, rec.Id);

                _bus.NotifyChanged(rec.Id);
                await _bus.PublishSummarize(rec.Id, ct);
                break;
            }
            case JobStage.Summarize:
            {
                var summ = sp.GetRequiredService<SummaryService>();
                var store = sp.GetRequiredService<TranscriptStore>();
                var llmo = sp.GetRequiredService<IOptions<LlmOptions>>().Value;
                var t = await db.Transcripts.FirstOrDefaultAsync(x => x.RecordingId == rec.Id, ct)
                        ?? throw new InvalidOperationException("Brak transkrypcji do podsumowania.");

                var s = await summ.SummarizeAsync(t.Text, t.Language, ct);
                var baseName = Path.GetFileNameWithoutExtension(rec.SourceName) + "_" + rec.Id;
                var full = s.Summary +
                    (s.Decisions.Count > 0 ? "\n\nDecyzje:\n- " + string.Join("\n- ", s.Decisions) : "") +
                    (s.Tasks.Count > 0 ? "\n\nZadania:\n- " + string.Join("\n- ", s.Tasks) : "");
                var path = store.WriteSummary(rec.Folder, baseName, full);

                db.Summaries.Add(new Summary
                {
                    RecordingId = rec.Id, Text = s.Summary,
                    Decisions = string.Join("\n", s.Decisions), Tasks = string.Join("\n", s.Tasks),
                    Model = llmo.Model, Path = path
                });
                rec.Job.Status = JobStatus.Summarized;
                rec.Job.Stage = JobStage.Index;
                Touch(rec.Job);
                await db.SaveChangesAsync(ct);
                _bus.NotifyChanged(rec.Id);
                await _bus.PublishIndex(rec.Id, ct);
                break;
            }
            case JobStage.Index:
            {
                var search = sp.GetRequiredService<SearchIndex>();
                var t = await db.Transcripts.FirstOrDefaultAsync(x => x.RecordingId == rec.Id, ct)
                        ?? throw new InvalidOperationException("Brak transkrypcji do indeksu.");
                search.Index(rec.Id, rec.SourceName, rec.Folder, t.Language, t.Text);

                rec.Job.Status = JobStatus.Ready;
                rec.Job.Stage = JobStage.Done;
                rec.Job.Error = null;
                Touch(rec.Job);
                await db.SaveChangesAsync(ct);
                _bus.NotifyChanged(rec.Id);
                _log.LogInformation("Nagranie #{id} gotowe (ready).", rec.Id);
                break;
            }
        }
    }

    private async Task Fail(PipelineMessage msg, JobStage stage, Exception ex, CancellationToken ct)
    {
        _log.LogError(ex, "Błąd etapu {stage} dla #{id} (próba {n})", stage, msg.RecordingId, msg.RetryCount);

        if (msg.RetryCount < _p.MaxRetries)
        {
            var next = msg with { RetryCount = msg.RetryCount + 1 };
            var ch = stage switch
            {
                JobStage.Transcribe => _bus.Transcribe,
                JobStage.Summarize => _bus.Summarize,
                _ => _bus.Index
            };
            await ch.Writer.WriteAsync(next, ct);
            return;
        }

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var job = await db.Jobs.FirstOrDefaultAsync(j => j.RecordingId == msg.RecordingId, ct);
        if (job != null)
        {
            job.Status = JobStatus.Failed;
            job.Error = ex.Message;
            job.RetryCount = msg.RetryCount;
            Touch(job);
            await db.SaveChangesAsync(ct);
            _bus.NotifyChanged(msg.RecordingId);
        }
    }

    private static void Touch(Job j) => j.UpdatedAt = DateTime.UtcNow;

    /// <summary>Czy ścieżka leży wewnątrz katalogu <paramref name="root"/> (trwały storage usługi głównej)?</summary>
    private static bool IsUnder(string root, string path)
    {
        try
        {
            var r = Path.GetFullPath(root).TrimEnd('\\', '/');
            var p = Path.GetFullPath(path);
            return p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || p.StartsWith(r + '/', StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// Usuwa roboczy plik audio z folderu usługi pomocniczej po przekazaniu transkrypcji i trwałym
    /// zapisie nagrania w storage usługi głównej. Nie usuwa, jeśli trwała kopia to ten sam plik
    /// (gdyby przeniesienie się nie powiodło) — żeby nie stracić jedynej kopii.
    /// </summary>
    private void DeleteHelperFile(string helperPath, string permanentPath, int recordingId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(helperPath) || !File.Exists(helperPath)) return;
            if (string.Equals(Path.GetFullPath(helperPath), Path.GetFullPath(permanentPath),
                    StringComparison.OrdinalIgnoreCase))
                return; // nagranie nie zostało przeniesione — zostawiamy plik roboczy
            File.Delete(helperPath);
            _log.LogInformation("Usługa pomocnicza wyczyściła plik roboczy nagrania #{id}: {path}", recordingId, helperPath);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Nie udało się wyczyścić pliku roboczego nagrania #{id}", recordingId);
        }
    }
}
