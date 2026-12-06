using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StorageService;

/// <summary>
/// Serce usługi Storage: jedyny zapisujący pliki na współdzielonym folderze.
///
/// - Trzyma cache w RAM (mapy id→węzeł oraz ścieżka→id) budowany EAGER na starcie:
///   przechodzi całe drzewo, czyta/uzgadnia każdy <c>.meta</c>, nadaje brakujące id.
/// - Metadane per folder w pliku <c>.meta</c> (+ <c>.meta.backup</c> zapisywany zaraz po udanym zapisie <c>.meta</c>).
/// - Przy odczycie: gdy <c>.meta</c> uszkodzony → czyta <c>.meta.backup</c> i nadpisuje nim <c>.meta</c>.
/// - Każda operacja read-modify-write na <c>.meta</c> folderu objęta zamkiem per folder (klucz = relPath folderu).
/// </summary>
public class MetaStore
{
    public const string RootId = "root";
    private const string MetaName = ".meta";
    private const string BackupName = ".meta.backup";

    private static readonly string[] AudioExt =
        { ".mp3", ".mp4", ".wav", ".flac", ".ogg", ".m4a" };

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _root;

    // Cache RAM (thread-safe).
    private readonly ConcurrentDictionary<string, Node> _byId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _byPath = new(StringComparer.Ordinal);

    // Zamki per folder (klucz = relPath folderu).
    private readonly ConcurrentDictionary<string, object> _locks = new(StringComparer.Ordinal);

    public MetaStore(string root)
    {
        _root = System.IO.Path.GetFullPath(root);
        Directory.CreateDirectory(_root);
    }

    public string Root => _root;
    public int CachedNodes => _byId.Count;

    private object FolderLock(string folderRelPath) => _locks.GetOrAdd(folderRelPath, _ => new object());

    // --- Pomocnicze ścieżki ---

    private string AbsPath(string relPath) =>
        relPath == "" ? _root : System.IO.Path.Combine(_root, relPath.Replace('/', System.IO.Path.DirectorySeparatorChar));

    private static string Combine(string folderRelPath, string name) =>
        folderRelPath == "" ? name : folderRelPath + "/" + name;

    private static bool IsMetaFile(string fileName) =>
        fileName.Equals(MetaName, StringComparison.Ordinal) || fileName.Equals(BackupName, StringComparison.Ordinal);

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static string Checksum(byte[] data) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string ChecksumFile(string path)
    {
        using var fs = File.OpenRead(path);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    // --- (De)serializacja .meta z obsługą backupu ---

    private MetaFile ReadMeta(string folderRelPath)
    {
        var dir = AbsPath(folderRelPath);
        var metaPath = System.IO.Path.Combine(dir, MetaName);
        var backupPath = System.IO.Path.Combine(dir, BackupName);

        if (File.Exists(metaPath))
        {
            try
            {
                return JsonSerializer.Deserialize<MetaFile>(File.ReadAllText(metaPath), Json) ?? new MetaFile();
            }
            catch
            {
                // Uszkodzony .meta → czytaj z backupu i nadpisz nim .meta.
                var fromBackup = TryReadBackup(backupPath);
                if (fromBackup is not null)
                {
                    File.WriteAllText(metaPath, File.ReadAllText(backupPath));
                    return fromBackup;
                }
            }
        }
        else if (File.Exists(backupPath))
        {
            // Brak .meta, jest backup → odtwórz .meta z backupu.
            var fromBackup = TryReadBackup(backupPath);
            if (fromBackup is not null)
            {
                File.WriteAllText(metaPath, File.ReadAllText(backupPath));
                return fromBackup;
            }
        }
        return new MetaFile();
    }

    private static MetaFile? TryReadBackup(string backupPath)
    {
        if (!File.Exists(backupPath)) return null;
        try { return JsonSerializer.Deserialize<MetaFile>(File.ReadAllText(backupPath), Json); }
        catch { return null; }
    }

    private void WriteMeta(string folderRelPath, MetaFile meta)
    {
        var dir = AbsPath(folderRelPath);
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(meta, Json);
        // Najpierw .meta, ZARAZ po udanym zapisie → .meta.backup.
        File.WriteAllText(System.IO.Path.Combine(dir, MetaName), json);
        File.WriteAllText(System.IO.Path.Combine(dir, BackupName), json);
    }

    /// <summary>Autorytatywne id z WŁASNEGO .meta folderu (null gdy brak/uszkodzony/pusty).</summary>
    private string? TryReadOwnMetaId(string folderRelPath)
    {
        var metaPath = System.IO.Path.Combine(AbsPath(folderRelPath), MetaName);
        if (!File.Exists(metaPath)) return null;
        try
        {
            var m = JsonSerializer.Deserialize<MetaFile>(File.ReadAllText(metaPath), Json);
            return string.IsNullOrEmpty(m?.Id) ? null : m!.Id;
        }
        catch { return null; }
    }

    // --- Budowa cache EAGER na starcie ---

    /// <summary>Przechodzi całe drzewo od root, uzgadnia wszystkie .meta i wypełnia cache.</summary>
    public void BuildCache()
    {
        _byId.Clear();
        _byPath.Clear();
        Directory.CreateDirectory(_root);

        var di = new DirectoryInfo(_root);
        _byId[RootId] = new Node
        {
            Id = RootId,
            Name = di.Name,
            Kind = "folder",
            Size = 0,
            Checksum = null,
            CreatedAt = di.CreationTimeUtc,
            ModifiedAt = di.LastWriteTimeUtc,
            RelPath = "",
            ParentId = null,
            ParentRelPath = null
        };
        _byPath[""] = RootId;

        WalkFolder("", RootId);
    }

    /// <summary>
    /// Uzgadnia .meta folderu z zawartością dysku i rejestruje węzły w cache; rekurencyjnie schodzi w podfoldery.
    /// Reconcile = dziecko z dysku nieopisane w .meta → dodaj z nowym id (bez rzucania);
    /// wpisy wskazujące nieistniejące pliki/foldery → przytnij; gdy coś się zmieniło → zapis .meta (+backup).
    /// </summary>
    private void WalkFolder(string folderRelPath, string folderId)
    {
        lock (FolderLock(folderRelPath))
        {
            var dir = AbsPath(folderRelPath);
            var meta = ReadMeta(folderRelPath);
            var changed = false;

            // Wymuś autorytatywne id tego folderu w jego własnym .meta.
            if (meta.Id != folderId) { meta.Id = folderId; changed = true; }

            var byName = new Dictionary<string, MetaEntry>(StringComparer.Ordinal);
            foreach (var e in meta.Entries) byName[e.Name] = e;

            var diskFiles = Directory.GetFiles(dir)
                .Where(f => !IsMetaFile(System.IO.Path.GetFileName(f)))
                .ToArray();
            var diskDirs = Directory.GetDirectories(dir);

            var newEntries = new List<MetaEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            // Pliki (id tylko we wpisie rodzica).
            foreach (var f in diskFiles)
            {
                var fi = new FileInfo(f);
                seen.Add(fi.Name);
                byName.TryGetValue(fi.Name, out var ex);

                MetaEntry entry;
                if (ex is { Kind: "file", Checksum: not null } && ex.Size == fi.Length)
                {
                    // Wpis aktualny — zachowaj id/checksum, odśwież tylko datę modyfikacji.
                    entry = ex with { ModifiedAt = fi.LastWriteTimeUtc };
                    if (entry.ModifiedAt != ex.ModifiedAt) changed = true;
                }
                else
                {
                    // Nowy lub zmieniony plik → nadaj/zachowaj id, policz rozmiar i sumę kontrolną.
                    entry = new MetaEntry(
                        ex?.Id ?? NewId(), fi.Name, "file",
                        fi.Length, ChecksumFile(f),
                        ex?.CreatedAt ?? fi.CreationTimeUtc, fi.LastWriteTimeUtc);
                    changed = true;
                }

                newEntries.Add(entry);
                RegisterFile(entry, folderRelPath, folderId);
            }

            // Podfoldery (id autorytatywne w ich własnym .meta).
            foreach (var d in diskDirs)
            {
                var name = System.IO.Path.GetFileName(d);
                seen.Add(name);
                var childRel = Combine(folderRelPath, name);
                byName.TryGetValue(name, out var ex);

                var cdi = new DirectoryInfo(d);
                // Zachowaj id po ręcznym move: własny .meta > kopia w rodzicu > nowy GUID.
                var childId = TryReadOwnMetaId(childRel) ?? ex?.Id ?? NewId();

                var entry = new MetaEntry(
                    childId, name, "folder", 0, null,
                    ex?.CreatedAt ?? cdi.CreationTimeUtc, cdi.LastWriteTimeUtc);
                if (ex is null || ex.Id != childId || ex.Kind != "folder") changed = true;
                newEntries.Add(entry);

                _byId[childId] = new Node
                {
                    Id = childId,
                    Name = name,
                    Kind = "folder",
                    Size = 0,
                    Checksum = null,
                    CreatedAt = entry.CreatedAt,
                    ModifiedAt = entry.ModifiedAt,
                    RelPath = childRel,
                    ParentId = folderId,
                    ParentRelPath = folderRelPath
                };
                _byPath[childRel] = childId;

                WalkFolder(childRel, childId);
            }

            // Przytnij wpisy wskazujące nieistniejące już dzieci.
            if (meta.Entries.Any(e => !seen.Contains(e.Name))) changed = true;

            meta.Entries = newEntries;
            if (changed) WriteMeta(folderRelPath, meta);
        }
    }

    private void RegisterFile(MetaEntry e, string folderRelPath, string folderId)
    {
        var rel = Combine(folderRelPath, e.Name);
        _byId[e.Id] = new Node
        {
            Id = e.Id,
            Name = e.Name,
            Kind = "file",
            Size = e.Size,
            Checksum = e.Checksum,
            CreatedAt = e.CreatedAt,
            ModifiedAt = e.ModifiedAt,
            RelPath = rel,
            ParentId = folderId,
            ParentRelPath = folderRelPath
        };
        _byPath[rel] = e.Id;
    }

    // --- Odczyt ---

    public Node? GetNode(string id) => _byId.TryGetValue(id, out var n) ? n : null;

    /// <summary>Rozwiązuje ścieżkę storage-relative (z wiodącym "/") na id/kind.</summary>
    public Node? Resolve(string path)
    {
        var rel = (path ?? "/").Replace('\\', '/').Trim('/');
        return _byPath.TryGetValue(rel, out var id) ? _byId.GetValueOrDefault(id) : null;
    }

    /// <summary>Strumień bajtów pliku (null gdy brak, to folder, albo plik zniknął z dysku).</summary>
    public (Stream stream, string name)? OpenContent(string id)
    {
        if (!_byId.TryGetValue(id, out var n) || n.Kind != "file") return null;
        var abs = AbsPath(n.RelPath);
        if (!File.Exists(abs)) return null;
        return (File.OpenRead(abs), n.Name);
    }

    public List<Node> AllFolders() =>
        _byId.Values.Where(n => n.Kind == "folder").OrderBy(n => n.RelPath, StringComparer.Ordinal).ToList();

    public List<Node> AllFiles() =>
        _byId.Values.Where(n => n.Kind == "file").OrderBy(n => n.RelPath, StringComparer.Ordinal).ToList();

    public static string Category(string ext) =>
        AudioExt.Contains(ext.ToLowerInvariant()) ? "audio"
        : ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) ? "transkrypcje"
        : "pozostałe";

    // --- Zapis / modyfikacja ---

    /// <summary>Tworzy podfolder; gdy nazwa już istnieje jako folder — zwraca jej id. null gdy rodzic nieznany/nie-folder.</summary>
    public string? CreateFolder(string parentId, string name)
    {
        if (!_byId.TryGetValue(parentId, out var parent) || parent.Kind != "folder") return null;
        var parentRel = parent.RelPath;
        var childRel = Combine(parentRel, name);

        lock (FolderLock(parentRel))
        {
            Directory.CreateDirectory(AbsPath(childRel));

            var meta = ReadMeta(parentRel);
            if (meta.Id == "") meta.Id = parentId;
            var ex = meta.Entries.FirstOrDefault(e => e.Name == name);
            var id = (ex is { Kind: "folder" }) ? ex.Id : NewId();

            var cdi = new DirectoryInfo(AbsPath(childRel));
            var entry = new MetaEntry(id, name, "folder", 0, null, cdi.CreationTimeUtc, cdi.LastWriteTimeUtc);
            meta.Entries.RemoveAll(e => e.Name == name);
            meta.Entries.Add(entry);
            WriteMeta(parentRel, meta);

            _byId[id] = new Node
            {
                Id = id,
                Name = name,
                Kind = "folder",
                Size = 0,
                Checksum = null,
                CreatedAt = entry.CreatedAt,
                ModifiedAt = entry.ModifiedAt,
                RelPath = childRel,
                ParentId = parentId,
                ParentRelPath = parentRel
            };
            _byPath[childRel] = id;

            // Zapisz WŁASNY .meta podfolderu z autorytatywnym id.
            lock (FolderLock(childRel))
            {
                WriteMeta(childRel, new MetaFile { Id = id, Entries = new() });
            }
            return id;
        }
    }

    /// <summary>Zapis pliku (surowe bajty). Nadpisanie istniejącej nazwy zachowuje id. null gdy rodzic nieznany/nie-folder.</summary>
    public (string id, long size, string checksum)? WriteFile(string parentId, string name, byte[] data)
    {
        if (!_byId.TryGetValue(parentId, out var parent) || parent.Kind != "folder") return null;
        var parentRel = parent.RelPath;

        lock (FolderLock(parentRel))
        {
            var abs = AbsPath(Combine(parentRel, name));
            File.WriteAllBytes(abs, data);

            var checksum = Checksum(data);
            var now = new FileInfo(abs).LastWriteTimeUtc;
            var meta = ReadMeta(parentRel);
            if (meta.Id == "") meta.Id = parentId;

            var ex = meta.Entries.FirstOrDefault(e => e.Name == name);
            var id = ex?.Id ?? NewId();                 // overwrite zachowuje id
            var entry = new MetaEntry(id, name, "file", data.LongLength, checksum,
                ex?.CreatedAt ?? now, now);
            meta.Entries.RemoveAll(e => e.Name == name);
            meta.Entries.Add(entry);
            WriteMeta(parentRel, meta);

            RegisterFile(entry, parentRel, parentId);
            return (id, data.LongLength, checksum);
        }
    }

    /// <summary>Zapis tekstu (UTF-8). Nadpisanie istniejącej nazwy zachowuje id.</summary>
    public (string id, long size)? WriteText(string parentId, string name, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var res = WriteFile(parentId, name, bytes);
        return res is null ? null : (res.Value.id, res.Value.size);
    }

    /// <summary>Przenosi plik/folder (id zachowane); dla folderu odświeża relPath całego poddrzewa. null gdy id nieznane.</summary>
    public (string id, string relPath)? Move(string id, string targetFolderId, string? newName)
    {
        if (!_byId.TryGetValue(id, out var node) || node.Id == RootId) return null;
        if (!_byId.TryGetValue(targetFolderId, out var target) || target.Kind != "folder") return null;

        var name = string.IsNullOrWhiteSpace(newName) ? node.Name : newName!;
        var srcRel = node.ParentRelPath!;
        var dstRel = target.RelPath;
        var oldRel = node.RelPath;
        var newRel = Combine(dstRel, name);

        // Zamki na oba foldery w stałej kolejności (ochrona przed zakleszczeniem).
        var keys = new[] { srcRel, dstRel }.Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();

        void Do()
        {
            var oldAbs = AbsPath(oldRel);
            var newAbs = AbsPath(newRel);
            if (node.Kind == "file") File.Move(oldAbs, newAbs, overwrite: true);
            else Directory.Move(oldAbs, newAbs);

            // Zdejmij wpis ze źródła.
            var srcMeta = ReadMeta(srcRel);
            var moved = srcMeta.Entries.FirstOrDefault(e => e.Id == id);
            srcMeta.Entries.RemoveAll(e => e.Id == id);
            WriteMeta(srcRel, srcMeta);

            // Dodaj wpis do celu z TYM SAMYM id (nowa nazwa).
            var dstMeta = ReadMeta(dstRel);
            if (dstMeta.Id == "") dstMeta.Id = targetFolderId;
            var entry = (moved ?? new MetaEntry(id, name, node.Kind, node.Size, node.Checksum, node.CreatedAt, node.ModifiedAt))
                        with { Name = name };
            dstMeta.Entries.RemoveAll(e => e.Name == name || e.Id == id);
            dstMeta.Entries.Add(entry);
            WriteMeta(dstRel, dstMeta);

            RewriteSubtree(oldRel, newRel, name, targetFolderId, dstRel);
        }

        lock (FolderLock(keys[0]))
        {
            if (keys.Length > 1) lock (FolderLock(keys[1])) Do();
            else Do();
        }
        return (id, newRel);
    }

    /// <summary>Aktualizuje relPath/ścieżki w cache dla przeniesionego węzła i (gdy folder) całego poddrzewa.</summary>
    private void RewriteSubtree(string oldRel, string newRel, string newName, string newParentId, string newParentRel)
    {
        var affected = _byId.Values
            .Where(n => n.RelPath == oldRel || n.RelPath.StartsWith(oldRel + "/", StringComparison.Ordinal))
            .ToList();

        foreach (var n in affected) _byPath.TryRemove(n.RelPath, out _);

        foreach (var n in affected)
        {
            if (n.RelPath == oldRel)
            {
                n.RelPath = newRel;
                n.Name = newName;
                n.ParentId = newParentId;
                n.ParentRelPath = newParentRel;
            }
            else
            {
                var suffix = n.RelPath.Substring(oldRel.Length); // zaczyna się od "/"
                n.RelPath = newRel + suffix;
                var idx = n.RelPath.LastIndexOf('/');
                n.ParentRelPath = idx < 0 ? "" : n.RelPath.Substring(0, idx);
                // ParentId wewnątrz poddrzewa pozostaje bez zmian.
            }
            _byPath[n.RelPath] = n.Id;
        }
    }

    /// <summary>Usuwa plik lub folder (rekurencyjnie), aktualizuje .meta rodzica i cache. false gdy id nieznane/root.</summary>
    public bool Delete(string id)
    {
        if (!_byId.TryGetValue(id, out var node) || node.Id == RootId) return false;
        var parentRel = node.ParentRelPath!;

        lock (FolderLock(parentRel))
        {
            var abs = AbsPath(node.RelPath);
            if (node.Kind == "file") { if (File.Exists(abs)) File.Delete(abs); }
            else { if (Directory.Exists(abs)) Directory.Delete(abs, recursive: true); }

            var meta = ReadMeta(parentRel);
            meta.Entries.RemoveAll(e => e.Id == id);
            WriteMeta(parentRel, meta);

            // Usuń węzeł i (gdy folder) całe poddrzewo z cache.
            var affected = _byId.Values
                .Where(n => n.Id == id || n.RelPath == node.RelPath || n.RelPath.StartsWith(node.RelPath + "/", StringComparison.Ordinal))
                .ToList();
            foreach (var n in affected)
            {
                _byId.TryRemove(n.Id, out _);
                _byPath.TryRemove(n.RelPath, out _);
            }
            return true;
        }
    }
}
