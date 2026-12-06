using System.Text.Json;
using RabbitMQ.Client;

namespace MainService.Messaging;

/// <summary>
/// Publikacja zadań do kolejek proxy (persistent, JSON camelCase wg kontraktu).
/// IModel nie jest thread-safe — publikacje serializujemy lockiem.
/// </summary>
public class RabbitPublisher : IDisposable
{
    private readonly RabbitConnection _conn;
    private readonly ILogger<RabbitPublisher> _log;
    private readonly object _lock = new();
    private IModel? _model;

    private static readonly JsonSerializerOptions J = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public RabbitPublisher(RabbitConnection conn, ILogger<RabbitPublisher> log)
    { _conn = conn; _log = log; }

    /// <summary>Publikuje zadanie transkrypcji do kolejki <c>audio.transcribe</c>.</summary>
    public void PublishTranscribe(int recordingId, string audioId, string folderId, string baseName, int retryCount = 0)
        => Publish(RabbitConnection.QueueTranscribe,
            new { recordingId, audioId, folderId, baseName, retryCount });

    /// <summary>Publikuje zadanie podsumowania do kolejki <c>text.summarize</c>.</summary>
    public void PublishSummarize(int recordingId, string transcriptId, string folderId, string baseName, string language, int retryCount = 0)
        => Publish(RabbitConnection.QueueSummarize,
            new { recordingId, transcriptId, folderId, baseName, language, retryCount });

    private void Publish(string queue, object message)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, J);
        lock (_lock)
        {
            var model = Model();
            var props = model.CreateBasicProperties();
            props.Persistent = true;            // delivery_mode=2
            props.ContentType = "application/json";
            model.BasicPublish(exchange: "", routingKey: queue, basicProperties: props, body: body);
        }
        _log.LogInformation("Opublikowano do kolejki {queue}", queue);
    }

    private IModel Model()
    {
        if (_model is { IsOpen: true }) return _model;
        _model = _conn.CreateModel();
        return _model;
    }

    public void Dispose()
    {
        try { _model?.Dispose(); } catch { /* zamknięcie kanału — błędy ignorujemy */ }
    }
}
