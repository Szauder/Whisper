namespace StorageService;

// Modele danych usługi Storage. JSON zawsze camelCase (ustawione w Program.cs).

/// <summary>
/// Pojedynczy wpis w pliku <c>.meta</c> folderu — opis bezpośredniego dziecka (pliku albo podfolderu).
/// Dla podfolderu <see cref="Id"/> jest zsynchronizowaną kopią — autorytatywne id leży w WŁASNYM <c>.meta</c> tego podfolderu.
/// Dla pliku id żyje wyłącznie tutaj (we wpisie rodzica).
/// </summary>
public record MetaEntry(
    string Id,
    string Name,
    string Kind,          // "file" albo "folder"
    long Size,
    string? Checksum,     // "sha256:..." dla pliku; null dla folderu
    DateTime CreatedAt,
    DateTime ModifiedAt);

/// <summary>Zawartość pliku <c>.meta</c> folderu: jego własne id oraz lista bezpośrednich dzieci.</summary>
public class MetaFile
{
    public string Id { get; set; } = "";
    public List<MetaEntry> Entries { get; set; } = new();
}

/// <summary>
/// Węzeł w cache RAM (plik albo folder). Klasa mutowalna — ścieżki aktualizujemy w miejscu przy przenoszeniu.
/// <see cref="RelPath"/> jest bez wiodącego ukośnika (root = pusty string).
/// </summary>
public class Node
{
    public required string Id { get; set; }
    public required string Name { get; set; }
    public required string Kind { get; set; }        // "file" albo "folder"
    public long Size { get; set; }
    public string? Checksum { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ModifiedAt { get; set; }

    public required string RelPath { get; set; }      // ścieżka względem root bez wiodącego "/"; root = ""
    public string? ParentId { get; set; }             // null tylko dla root
    public string? ParentRelPath { get; set; }        // relPath folderu-rodzica; "" gdy rodzicem jest root; null dla root

    /// <summary>Ścieżka folderu-rodzica z wiodącym "/" (np. "/", "/podfolder"); null dla root.</summary>
    public string? Folder => ParentRelPath is null ? null : "/" + ParentRelPath;

    /// <summary>Ścieżka tego węzła (jako folderu) z wiodącym "/": root = "/".</summary>
    public string Path => RelPath == "" ? "/" : "/" + RelPath;
}
