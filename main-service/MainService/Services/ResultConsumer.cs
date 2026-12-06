using System.Text.Json;
using MainService.Config;
using MainService.Data;
using MainService.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace MainService.Services;

/// <summary>
/// Konsument kolejki wyników <c>jobs.results</c> (prefetch=1, ręczny ack). Na podstawie etapu/statusu
/// aktualizuje bazę, publikuje kolejny etap pipeline i powiadamia UI. Odpowiednik dawnego PipelineWorker,
/// ale sterowany wiadomościami od proxy (RabbitMQ), a pliki czyta ze Storage (nigdy z dysku lokalnego).
/// </summary>
public class ResultConsumer : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly RabbitConnection _conn;
    private readonly RabbitPublisher _pub;
    private readonly JobBus _bus;
    private readonly PipelineOptions _p;
    private readonly ILogger<ResultConsumer> _log;

    private IModel? _model;

    public ResultConsumer(IServiceScopeFactory scopes, RabbitConnection conn, RabbitPublisher pub,
        JobBus bus, IOptions<PipelineOptions> p, ILogger<ResultConsumer> log)
    { _scopes = scopes; _conn = conn; _pub = pub; _bus = bus; _p = p.Value; _log = log; }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Połączenie leniwe — próbujemy aż broker będzie dostępny (nie wywracamy usługi na starcie).
        _ = Task.Run(() => StartConsuming(stoppingToken), stoppingToken);
        return Task.CompletedTask;
    }

    private async Task StartConsuming(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _model == null)
        {
            try
            {
                _model = _conn.CreateModel();
                // prefetch z konfiguracji Rabbit (kontrakt: 1) + ręczny ack.
                _model.BasicQos(0, (ushort)Math.Max(1, _conn.Options.Prefetch), false);

                var consumer = new EventingBasicConsumer(_model);
                consumer.Received += OnReceived;
                _model.BasicConsume(queue: RabbitConnection.QueueResults, autoAck: false, consumer: consumer);
                _log.LogInformation("Nasłuch kolejki {q} (prefetch={n}, ręczny ack).",
                    RabbitConnection.QueueResults, _conn.Options.Prefetch);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "RabbitMQ niedostępny — ponowię za 5 s.");
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch { }
            }
        }
    }

    private void OnReceived(object? sender, BasicDeliverEventArgs ea)
    {
        // EventingBasicConsumer woła synchronicznie — mostek do async z ręcznym ack/nack.
        _ = HandleAsync(ea);
    }

    private async Task HandleAsync(BasicDeliverEventArgs ea)
    {
        var model = _model!;
        try
        {
            var json = System.Text.Encoding.UTF8.GetString(ea.Body.Span);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            int recordingId = GetInt(root, "recordingId") ?? 0;
            string stage = GetStr(root, "stage") ?? "";
            string status = GetStr(root, "status") ?? "";

            if (status == "error")
                await HandleError(recordingId, stage, GetStr(root, "error") ?? "nieznany błąd");
            else if (stage == "transcribe")
                await HandleTranscribeOk(recordingId, root);
            else if (stage == "summarize")
                await HandleSummarizeOk(recordingId, root);
            else
                _log.LogWarning("Nieznany etap/status w wyniku: stage={s} status={st}", stage, status);

            model.BasicAck(ea.DeliveryTag, multiple: false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Błąd obsługi wyniku — nack bez ponownej kolejki.");
            // Nie zapętlamy uszkodzonej wiadomości (logika retry jest po stronie statusu „error").
            try { model.BasicNack(ea.DeliveryTag, multiple: false, requeue: false); } catch { }
        }
    }

    // --- transcribe: ok ---
    private async Task HandleTranscribeOk(int recordingId, JsonElement root)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        var storage = sp.GetRequiredService<StorageClient>();

        var rec = await db.Recordings.Include(r => r.Job).FirstOrDefaultAsync(r => r.Id == recordingId);
        if (rec?.Job == null) { _log.LogWarning("Brak nagrania/zadania #{id}", recordingId); return; }

        string transcriptId = GetStr(root, "transcriptId") ?? "";
        string language = GetStr(root, "language") ?? "";
        double? confidence = GetDouble(root, "confidence");
        double duration = GetDouble(root, "durationSec") ?? 0;

        // Tekst transkrypcji pobieramy ze Storage (nigdy z kolejki — tam są tylko id).
        var text = string.IsNullOrEmpty(transcriptId) ? "" : await storage.DownloadTextAsync(transcriptId);

        db.Transcripts.Add(new Transcript
        {
            RecordingId = rec.Id,
            Language = language,
            Confidence = confidence,
            DurationSec = duration,
            Path = transcriptId,   // Path przechowuje teraz id w Storage
            Text = text
        });
        rec.Job.Status = JobStatus.Transcribed;
        rec.Job.Stage = JobStage.Summarize;
        rec.Job.Error = null;
        rec.Job.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        _bus.NotifyChanged(rec.Id);

        // Publikacja kolejnego etapu → proxy-text.
        var folderId = await ResolveFolderId(storage, rec.Folder);
        var baseName = Path.GetFileNameWithoutExtension(rec.SourceName);
        _pub.PublishSummarize(rec.Id, transcriptId, folderId, baseName, language, rec.Job.RetryCount);
    }

    // --- summarize: ok ---
    private async Task HandleSummarizeOk(int recordingId, JsonElement root)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        var search = sp.GetRequiredService<SearchIndex>();

        var rec = await db.Recordings.Include(r => r.Job).FirstOrDefaultAsync(r => r.Id == recordingId);
        if (rec?.Job == null) { _log.LogWarning("Brak nagrania/zadania #{id}", recordingId); return; }

        string summaryId = GetStr(root, "summaryId") ?? "";
        string summaryText = GetStr(root, "summaryText") ?? "";
        var decisions = GetStrArray(root, "decisions");
        var tasks = GetStrArray(root, "tasks");
        string model = GetStr(root, "model") ?? "";

        db.Summaries.Add(new Summary
        {
            RecordingId = rec.Id,
            Text = summaryText,
            Decisions = string.Join("\n", decisions),
            Tasks = string.Join("\n", tasks),
            Model = model,
            Path = summaryId   // Path przechowuje id w Storage
        });

        // Indeks lokalny (FTS) na podstawie zapisanej transkrypcji.
        var t = await db.Transcripts.AsNoTracking().FirstOrDefaultAsync(x => x.RecordingId == rec.Id);
        if (t != null)
            search.Index(rec.Id, rec.SourceName, rec.Folder, t.Language, t.Text);

        rec.Job.Status = JobStatus.Ready;
        rec.Job.Stage = JobStage.Done;
        rec.Job.Error = null;
        rec.Job.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        _bus.NotifyChanged(rec.Id);
        _log.LogInformation("Nagranie #{id} gotowe (ready).", rec.Id);
    }

    // --- error: retry do MaxRetries, potem Failed ---
    private async Task HandleError(int recordingId, string stage, string error)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        var storage = sp.GetRequiredService<StorageClient>();

        var rec = await db.Recordings.Include(r => r.Job).Include(r => r.Transcript)
            .FirstOrDefaultAsync(r => r.Id == recordingId);
        if (rec?.Job == null) { _log.LogWarning("Brak nagrania/zadania #{id} (error)", recordingId); return; }

        _log.LogError("Błąd etapu {stage} dla #{id} (próba {n}): {err}", stage, recordingId, rec.Job.RetryCount, error);

        if (rec.Job.RetryCount < _p.MaxRetries)
        {
            rec.Job.RetryCount += 1;
            rec.Job.Error = error;
            rec.Job.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            _bus.NotifyChanged(rec.Id);

            var folderId = await ResolveFolderId(storage, rec.Folder);
            var baseName = Path.GetFileNameWithoutExtension(rec.SourceName);
            if (stage == "summarize" && rec.Transcript != null)
                _pub.PublishSummarize(rec.Id, rec.Transcript.Path, folderId, baseName, rec.Transcript.Language, rec.Job.RetryCount);
            else // transcribe (lub nieznany) — ponów transkrypcję; audioId trzymamy w StoredPath
                _pub.PublishTranscribe(rec.Id, rec.StoredPath, folderId, baseName, rec.Job.RetryCount);
            return;
        }

        rec.Job.Status = JobStatus.Failed;
        rec.Job.Error = error;
        rec.Job.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        _bus.NotifyChanged(rec.Id);
    }

    /// <summary>Ścieżka folderu → id w Storage. Korzeń ("/" lub puste) = "root".</summary>
    private static async Task<string> ResolveFolderId(StorageClient storage, string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || folder == "/") return "root";
        return await storage.ResolveAsync(folder) ?? "root";
    }

    public override void Dispose()
    {
        try { _model?.Dispose(); } catch { }
        base.Dispose();
    }

    // --- pomocnicze odczyty JSON ---
    private static string? GetStr(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static int? GetInt(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
    private static double? GetDouble(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    private static List<string> GetStrArray(JsonElement e, string name)
    {
        var list = new List<string>();
        if (e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array)
            foreach (var x in a.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String) list.Add(x.GetString() ?? "");
        return list;
    }
}
