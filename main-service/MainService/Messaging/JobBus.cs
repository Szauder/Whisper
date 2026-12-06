namespace MainService.Messaging;

/// <summary>
/// Lekki notyfikator zmian stanu zadań dla UI (Blazor). Po przejściu na RabbitMQ to jedyna rola
/// tej klasy — pipeline nie korzysta już z kanałów w procesie. Strony (Pliki, Zadania) subskrybują
/// <see cref="JobChanged"/> i odświeżają się po zmianie w bazie dokonanej przez ResultConsumer/RecordingService.
/// </summary>
public class JobBus
{
    /// <summary>Zdarzenie zmiany stanu zadania — UI odświeża się na jego podstawie.</summary>
    public event Action<int>? JobChanged;

    public void NotifyChanged(int recordingId) => JobChanged?.Invoke(recordingId);
}
