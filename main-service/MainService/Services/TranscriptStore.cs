using MainService.Config;
using Microsoft.Extensions.Options;

namespace MainService.Services;

/// <summary>Zapis lekkich artefaktów tekstowych (transkrypcje, podsumowania) do folderu storage usługi głównej.</summary>
public class TranscriptStore
{
    private readonly AppOptions _app;
    public string Root { get; }

    public TranscriptStore(IOptions<AppOptions> app)
    {
        _app = app.Value;
        Root = Path.GetFullPath(_app.StoragePath);
        Directory.CreateDirectory(Root);
    }

    private string FolderDir(string folder)
    {
        // Kanonizacja ścieżki folderu w obrębie storage (ochrona przed path traversal także w nazwie folderu).
        var rel = (folder ?? "/").Replace('\\', '/').Trim('/');
        var full = Path.GetFullPath(Path.Combine(Root, rel));
        if (!full.StartsWith(Root, StringComparison.OrdinalIgnoreCase)) full = Root;
        Directory.CreateDirectory(full);
        return full;
    }

    public string WriteTranscript(string folder, string baseName, string text)
    {
        var dir = FolderDir(folder);
        var path = Path.Combine(dir, Safe(baseName) + ".txt");
        File.WriteAllText(path, text);
        return path;
    }

    public string WriteSummary(string folder, string baseName, string text)
    {
        var dir = FolderDir(folder);
        var path = Path.Combine(dir, Safe(baseName) + ".summary.txt");
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>
    /// Trwały zapis NAGRANIA (ciężki plik audio) w storage usługi głównej — po odebraniu transkrypcji
    /// od usługi pomocniczej. Nazwa parowana z transkrypcją (ten sam baseName + oryginalne rozszerzenie).
    /// </summary>
    public string StoreRecording(string folder, string baseName, string ext, string sourcePath)
    {
        var dir = FolderDir(folder);
        var path = Path.Combine(dir, Safe(baseName) + ext);
        File.Copy(sourcePath, path, overwrite: true);
        return path;
    }

    private static readonly string[] AudioExt =
        { ".mp3", ".mp4", ".wav", ".flac", ".ogg", ".m4a" };

    /// <summary>Kategoria pliku dla widoku „Pliki” (filtry: audio / transkrypcje / pozostałe).</summary>
    public static string Classify(string ext) =>
        AudioExt.Contains(ext.ToLowerInvariant()) ? "audio"
        : ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) ? "transkrypcje"
        : "pozostałe";

    /// <summary>Spłaszczona struktura plików w storage usługi głównej — źródło dla widoku „Pliki”.</summary>
    public List<StorageFile> ListFiles()
    {
        var list = new List<StorageFile>();
        if (!Directory.Exists(Root)) return list;
        foreach (var f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            var fi = new FileInfo(f);
            var rel = Path.GetRelativePath(Root, f).Replace('\\', '/');
            var dirPart = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
            var folder = string.IsNullOrEmpty(dirPart) ? "/" : "/" + dirPart;
            list.Add(new StorageFile(fi.Name, folder, rel, f,
                Classify(fi.Extension), fi.Length, fi.LastWriteTime, fi.Extension.ToLowerInvariant()));
        }
        return list.OrderBy(x => x.Folder).ThenByDescending(x => x.Modified).ToList();
    }

    /// <summary>Lista folderów (struktura) w storage — używana przez UI i narzędzie czatu.</summary>
    public List<string> ListFolders()
    {
        var list = new List<string> { "/" };
        foreach (var d in Directory.EnumerateDirectories(Root, "*", SearchOption.AllDirectories))
            list.Add("/" + Path.GetRelativePath(Root, d).Replace('\\', '/'));
        return list.Distinct().OrderBy(x => x).ToList();
    }

    public void EnsureFolder(string folder) => FolderDir(folder);

    /// <summary>Ścieżka pełna w obrębie Root BEZ tworzenia folderu (do usuwania/walidacji).</summary>
    private string Resolve(string rel)
    {
        var r = (rel ?? "/").Replace('\\', '/').Trim('/');
        var full = Path.GetFullPath(Path.Combine(Root, r));
        return full.StartsWith(Root, StringComparison.OrdinalIgnoreCase) ? full : Root;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Usuwa folder (rekurencyjnie) w obrębie storage. Nie pozwala usunąć korzenia.</summary>
    public bool DeleteFolder(string folder)
    {
        var full = Resolve(folder);
        if (SamePath(full, Root)) return false;
        if (!Directory.Exists(full)) return false;
        Directory.Delete(full, recursive: true);
        return true;
    }

    /// <summary>Usuwa pojedynczy plik (po ścieżce względnej w obrębie storage).</summary>
    public bool DeleteFile(string relPath)
    {
        var full = Resolve(relPath);
        if (SamePath(full, Root) || !File.Exists(full)) return false;
        File.Delete(full);
        return true;
    }

    private static string Safe(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "transcript" : name;
    }
}

/// <summary>Pozycja w strukturze plików storage (widok „Pliki”).</summary>
public record StorageFile(
    string Name, string Folder, string RelPath, string FullPath,
    string Category, long Size, DateTime Modified, string Ext);
