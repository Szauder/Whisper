namespace MainService.Services;

/// <summary>
/// Pamięta wybór filtra stanów na zakładce „Zadania" między przełączeniami zakładek.
/// Zarejestrowana jako scoped → żyje przez cały obwód Blazor (jedna sesja przeglądarki),
/// więc wybór nie znika po przejściu na inną zakładkę i powrocie.
/// </summary>
public class TaskFilterState
{
    // Domyślnie: „w kolejce" oraz „w trakcie".
    public HashSet<string> SelectedStates { get; } = new() { "queued", "active" };
}
