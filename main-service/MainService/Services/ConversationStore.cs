namespace MainService.Services;

/// <summary>
/// Pamięć konwersacji z asystentem trzymana wyłącznie w RAM procesu usługi głównej.
///
/// Zarejestrowana jako singleton, więc rozmowa przeżywa nawigację między zakładkami
/// i ponowne połączenie obwodu Blazor, ale „ulatnia się" po zatrzymaniu usługi —
/// nic nie jest zapisywane na dysk ani do bazy. Dostęp jest synchronizowany, bo
/// singleton może być używany przez wiele obwodów naraz.
/// </summary>
public sealed class ConversationStore
{
    /// <summary>Jedna pozycja rozmowy (pytanie użytkownika lub odpowiedź asystenta).</summary>
    public sealed record Entry(
        string Role,
        string Text,
        List<ChatSource>? Sources = null,
        List<ChatToolCall>? Tools = null,
        long? ElapsedMs = null);

    private readonly List<Entry> _messages = new();
    private readonly object _lock = new();

    /// <summary>Migawka rozmowy (kopia do bezpiecznego renderowania).</summary>
    public IReadOnlyList<Entry> Snapshot()
    {
        lock (_lock) return _messages.ToList();
    }

    public int Count
    {
        get { lock (_lock) return _messages.Count; }
    }

    public void Add(Entry entry)
    {
        lock (_lock) _messages.Add(entry);
    }

    public void Clear()
    {
        lock (_lock) _messages.Clear();
    }
}
