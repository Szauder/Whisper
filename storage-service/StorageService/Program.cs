using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using StorageService;

var builder = WebApplication.CreateBuilder(args);

// JSON zawsze camelCase (spójnie z kontraktem).
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
});

// Root współdzielonego folderu z konfiguracji (Storage:Root), domyślnie ../storage.
// Ścieżkę względną rozwiązujemy względem katalogu projektu (ContentRootPath), nie bieżącego
// katalogu procesu — dzięki temu działa niezależnie od tego, skąd uruchomiono usługę.
var root = builder.Configuration["Storage:Root"];
if (string.IsNullOrWhiteSpace(root))
    root = "../storage";
if (!Path.IsPathRooted(root))
    root = Path.Combine(builder.Environment.ContentRootPath, root);

var store = new MetaStore(root);
builder.Services.AddSingleton(store);

var app = builder.Build();

// EAGER budowa cache na starcie: przejście całego drzewa, uzgodnienie wszystkich .meta.
store.BuildCache();
app.Logger.LogInformation("Storage gotowy. Root={Root}, węzłów w cache={Count}", store.Root, store.CachedNodes);

// --- Sondy ---

app.MapGet("/alive", () => Results.Json(new { status = "alive", node = "NODE-STORAGE" }));

app.MapGet("/healthz", (MetaStore s) =>
    Results.Json(new { status = "ok", root = s.Root, cachedNodes = s.CachedNodes }));

// --- Odczyt ---

// Ścieżka → id/kind.
app.MapGet("/resolve", (string path, MetaStore s) =>
{
    var n = s.Resolve(path);
    return n is null ? Results.NotFound() : Results.Json(new { id = n.Id, kind = n.Kind });
});

// Metadane węzła.
app.MapGet("/nodes/{id}", (string id, MetaStore s) =>
{
    var n = s.GetNode(id);
    return n is null ? Results.NotFound() : Results.Json(new
    {
        id = n.Id,
        name = n.Name,
        kind = n.Kind,
        folder = n.Folder,
        relPath = n.RelPath,
        size = n.Size,
        checksum = n.Checksum,
        createdAt = n.CreatedAt,
        modifiedAt = n.ModifiedAt
    });
});

// Strumień zawartości pliku.
app.MapGet("/nodes/{id}/content", (string id, MetaStore s) =>
{
    var c = s.OpenContent(id);
    return c is null
        ? Results.NotFound()
        : Results.Stream(c.Value.stream, "application/octet-stream", c.Value.name);
});

// --- Zapis / modyfikacja ---

// Utwórz podfolder.
app.MapPost("/folders", (string parentId, string name, MetaStore s) =>
{
    var id = s.CreateFolder(parentId, name);
    return id is null ? Results.NotFound() : Results.Json(new { id }, statusCode: 201);
});

// Zapis pliku (body = surowe bajty).
app.MapPost("/folders/{parentId}/files", async (string parentId, string name, HttpRequest req, MetaStore s) =>
{
    using var ms = new MemoryStream();
    await req.Body.CopyToAsync(ms);
    var res = s.WriteFile(parentId, name, ms.ToArray());
    return res is null
        ? Results.NotFound()
        : Results.Json(new { id = res.Value.id, size = res.Value.size, checksum = res.Value.checksum }, statusCode: 201);
});

// Zapis tekstu (body = UTF-8 text/plain).
app.MapPost("/folders/{parentId}/text", async (string parentId, string name, HttpRequest req, MetaStore s) =>
{
    using var reader = new StreamReader(req.Body, Encoding.UTF8);
    var text = await reader.ReadToEndAsync();
    var res = s.WriteText(parentId, name, text);
    return res is null
        ? Results.NotFound()
        : Results.Json(new { id = res.Value.id, size = res.Value.size }, statusCode: 201);
});

// Przeniesienie (id zachowane).
app.MapPost("/nodes/{id}/move", (string id, string targetFolderId, string? newName, MetaStore s) =>
{
    var res = s.Move(id, targetFolderId, newName);
    return res is null ? Results.NotFound() : Results.Json(new { id = res.Value.id, relPath = res.Value.relPath });
});

// Usunięcie (folder rekurencyjnie).
app.MapDelete("/nodes/{id}", (string id, MetaStore s) =>
    s.Delete(id) ? Results.Json(new { deleted = true }) : Results.NotFound());

// --- Listy dla UI ---

// Wszystkie foldery (łącznie z root; path "/").
app.MapGet("/folders", (MetaStore s) =>
    Results.Json(s.AllFolders().Select(n => new { id = n.Id, path = n.Path })));

// Płaska lista plików (widok „Pliki").
app.MapGet("/files", (MetaStore s) =>
    Results.Json(s.AllFiles().Select(n =>
    {
        var ext = Path.GetExtension(n.Name).ToLowerInvariant();
        return new
        {
            id = n.Id,
            name = n.Name,
            folder = n.Folder,
            relPath = n.RelPath,
            category = MetaStore.Category(ext),
            size = n.Size,
            modifiedAt = n.ModifiedAt,
            ext
        };
    })));

app.Run();
