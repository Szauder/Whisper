using MainService.Config;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace MainService.Messaging;

/// <summary>
/// Pojedyncze połączenie do RabbitMQ (singleton). Tworzy połączenie leniwie i deklaruje durable
/// kolejki wg kontraktu: <c>audio.transcribe</c>, <c>text.summarize</c>, <c>jobs.results</c>.
/// Wymiana domyślna ("") + routing key = nazwa kolejki.
/// </summary>
public class RabbitConnection : IDisposable
{
    public const string QueueTranscribe = "audio.transcribe";
    public const string QueueSummarize = "text.summarize";
    public const string QueueResults = "jobs.results";

    private readonly RabbitOptions _o;
    private readonly ILogger<RabbitConnection> _log;
    private readonly object _lock = new();
    private IConnection? _conn;

    public RabbitConnection(IOptions<RabbitOptions> o, ILogger<RabbitConnection> log)
    { _o = o.Value; _log = log; }

    public RabbitOptions Options => _o;

    /// <summary>Otwiera (jeśli trzeba) połączenie. Wołane leniwie, nie na starcie usługi.</summary>
    private IConnection Connection()
    {
        lock (_lock)
        {
            if (_conn is { IsOpen: true }) return _conn;
            var factory = new ConnectionFactory
            {
                HostName = _o.Host,
                Port = _o.Port,
                UserName = _o.User,
                Password = _o.Password,
                VirtualHost = "/",
                AutomaticRecoveryEnabled = true
            };
            _conn = factory.CreateConnection("main-service");
            _log.LogInformation("Połączono z RabbitMQ {host}:{port}", _o.Host, _o.Port);
            return _conn;
        }
    }

    /// <summary>Tworzy kanał i deklaruje durable kolejki kontraktu.</summary>
    public IModel CreateModel()
    {
        var model = Connection().CreateModel();
        DeclareQueues(model);
        return model;
    }

    /// <summary>Deklaracja durable kolejek (idempotentna).</summary>
    public static void DeclareQueues(IModel model)
    {
        foreach (var q in new[] { QueueTranscribe, QueueSummarize, QueueResults })
            model.QueueDeclare(queue: q, durable: true, exclusive: false, autoDelete: false, arguments: null);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); } catch { /* zamknięcie połączenia — błędy ignorujemy */ }
    }
}
