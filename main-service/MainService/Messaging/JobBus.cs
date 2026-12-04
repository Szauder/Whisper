using System.Threading.Channels;
using MainService.Config;
using Microsoft.Extensions.Options;

namespace MainService.Messaging;

/// <summary>
/// In-process hand-off między etapami (odpowiednik proxy z OPIS_PROJEKTU).
/// UWAGA: zgodnie z uwagi.txt (pkt 2) KOLEJKOWANIE ZOSTAŁO USUNIĘTE — nie ma prefetchu „w przód".
/// Każdy etap pobiera dane potrzebne do JEDNEGO zadania, wykonuje je, a dane wejściowe usuwa
/// (plik audio kasowany po dostarczeniu transkrypcji do usługi głównej). Pojemność kanału = Prefetch = 1
/// i pojedynczy konsument, więc proxy nie gromadzi zadań ani danych na zapas.
/// </summary>
public class JobBus
{
    public Channel<PipelineMessage> Transcribe { get; }
    public Channel<PipelineMessage> Summarize { get; }
    public Channel<PipelineMessage> Index { get; }

    /// <summary>Zdarzenie zmiany stanu zadania — UI odświeża się na jego podstawie.</summary>
    public event Action<int>? JobChanged;

    public JobBus(IOptions<PipelineOptions> opt)
    {
        var cap = Math.Max(1, opt.Value.Prefetch); // bez kolejkowania: 1 zadanie naraz (uwagi.txt pkt 2)
        var o = new BoundedChannelOptions(cap)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        };
        Transcribe = System.Threading.Channels.Channel.CreateBounded<PipelineMessage>(o);
        Summarize = System.Threading.Channels.Channel.CreateBounded<PipelineMessage>(o);
        Index = System.Threading.Channels.Channel.CreateBounded<PipelineMessage>(o);
    }

    public void NotifyChanged(int recordingId) => JobChanged?.Invoke(recordingId);

    public ValueTask PublishTranscribe(int recordingId, CancellationToken ct = default)
        => Transcribe.Writer.WriteAsync(new PipelineMessage(recordingId), ct);
    public ValueTask PublishSummarize(int recordingId, CancellationToken ct = default)
        => Summarize.Writer.WriteAsync(new PipelineMessage(recordingId), ct);
    public ValueTask PublishIndex(int recordingId, CancellationToken ct = default)
        => Index.Writer.WriteAsync(new PipelineMessage(recordingId), ct);
}

public record PipelineMessage(int RecordingId, int RetryCount = 0);
