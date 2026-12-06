using MainService.Components;
using MainService.Config;
using MainService.Data;
using MainService.Messaging;
using MainService.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// --- Konfiguracja (opcje per sekcja) ---
builder.Services.Configure<AppOptions>(builder.Configuration.GetSection(AppOptions.Section));
builder.Services.Configure<PipelineOptions>(builder.Configuration.GetSection(PipelineOptions.Section));
builder.Services.Configure<WhisperOptions>(builder.Configuration.GetSection(WhisperOptions.Section));
builder.Services.Configure<LlmOptions>(builder.Configuration.GetSection(LlmOptions.Section));
builder.Services.Configure<RagOptions>(builder.Configuration.GetSection(RagOptions.Section));
builder.Services.Configure<SecurityOptions>(builder.Configuration.GetSection(SecurityOptions.Section));
builder.Services.Configure<NodesOptions>(builder.Configuration.GetSection(NodesOptions.Section));
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.Section));
builder.Services.Configure<RabbitOptions>(builder.Configuration.GetSection(RabbitOptions.Section));

var appOpts = builder.Configuration.GetSection(AppOptions.Section).Get<AppOptions>() ?? new AppOptions();
var storageOpts = builder.Configuration.GetSection(StorageOptions.Section).Get<StorageOptions>() ?? new StorageOptions();

// --- Folder bazy SQLite (pliki nagrań/transkrypcji trzyma już usługa Storage, nie dysk lokalny) ---
var dbDir = Path.GetDirectoryName(Path.GetFullPath(
    appOpts.Database.Replace("Data Source=", "", StringComparison.OrdinalIgnoreCase).Trim()));
if (!string.IsNullOrEmpty(dbDir)) Directory.CreateDirectory(dbDir);

// --- Baza danych (EF Core SQLite) ---
builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite(appOpts.Database));

// --- Blazor ---
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

// --- Magistrala (notyfikator UI) i usługi ---
builder.Services.AddSingleton<JobBus>();
builder.Services.AddSingleton<SearchIndex>();
builder.Services.AddSingleton<PowerShellRunner>();
// Historia czatu trzymana w RAM — przeżywa nawigację/reconnect, ginie z procesem.
builder.Services.AddSingleton<ConversationStore>();

// --- Storage (jedyny magazyn plików) — typowany HttpClient ---
builder.Services.AddHttpClient<StorageClient>(c =>
{
    c.BaseAddress = new Uri(storageOpts.BaseUrl.TrimEnd('/') + "/");
    c.Timeout = TimeSpan.FromMinutes(10); // uploady dużych plików audio
});

// --- RabbitMQ: połączenie, publikacja, konsument wyników ---
builder.Services.AddSingleton<RabbitConnection>();
builder.Services.AddSingleton<RabbitPublisher>();
builder.Services.AddHostedService<ResultConsumer>();

builder.Services.AddHttpClient<LlmClient>();
builder.Services.AddScoped<SummaryService>();
builder.Services.AddScoped<RecordingService>();
builder.Services.AddScoped<ChatService>();
builder.Services.AddScoped<TaskFilterState>();

var app = builder.Build();

// --- Inicjalizacja schematu (DB + FTS) ---
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    scope.ServiceProvider.GetRequiredService<SearchIndex>().EnsureSchema();
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStaticFiles();
app.UseAntiforgery();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

// ==================== API HTTP ====================

// Upload pliku audio: bajty trafiają do usługi Storage (korzeń). Zwraca id pliku w Storage.
app.MapPost("/api/audio/files", async (HttpRequest req, StorageClient storage, CancellationToken ct) =>
{
    if (!req.HasFormContentType) return Results.BadRequest("Wymagany multipart/form-data.");
    var form = await req.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file == null) return Results.BadRequest("Brak pola 'file'.");
    await using var s = file.OpenReadStream();
    var r = await storage.UploadFileAsync("root", file.FileName, s, ct);
    return Results.Ok(new { fileId = r.Id, checksum = r.Checksum, size = r.Size, sourceName = file.FileName });
}).DisableAntiforgery();

// Rejestracja nagrania (plik już w Storage) + publikacja audio.transcribe.
app.MapPost("/api/recordings", async (RegisterDto dto, RecordingService recs, StorageClient storage, CancellationToken ct) =>
{
    var node = await storage.GetNodeAsync(dto.FileId, ct);
    if (node == null) return Results.NotFound("Nie znaleziono pliku w Storage dla podanego fileId.");
    var name = string.IsNullOrWhiteSpace(dto.SourceName) ? node.Name : dto.SourceName;
    var rec = await recs.RegisterAsync(dto.FileId, name, dto.Folder ?? "/", node.Size, node.Checksum, ct);
    return Results.Ok(new { id = rec.Id, status = rec.Job?.Status.ToString().ToLower() });
});

app.MapGet("/api/recordings", async (RecordingService recs, CancellationToken ct) =>
    Results.Ok((await recs.ListAsync(ct)).Select(r => new
    {
        r.Id, r.SourceName, r.Folder, status = r.Job?.Status.ToString().ToLower(),
        stage = r.Job?.Stage.ToString().ToLower(), language = r.Transcript?.Language
    })));

app.MapGet("/api/recordings/{id:int}", async (int id, RecordingService recs, CancellationToken ct) =>
{
    var r = await recs.GetAsync(id, ct);
    return r == null ? Results.NotFound() : Results.Ok(new
    {
        r.Id, r.SourceName, r.Folder, r.Checksum,
        status = r.Job?.Status.ToString().ToLower(),
        language = r.Transcript?.Language, confidence = r.Transcript?.Confidence,
        transcript = r.Transcript?.Text, summary = r.Summary?.Text,
        decisions = r.Summary?.Decisions, tasks = r.Summary?.Tasks, error = r.Job?.Error
    });
});

app.MapGet("/api/jobs/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
{
    var j = await db.Jobs.FirstOrDefaultAsync(x => x.RecordingId == id, ct);
    return j == null ? Results.NotFound() : Results.Ok(new
    { recordingId = j.RecordingId, status = j.Status.ToString().ToLower(), stage = j.Stage.ToString().ToLower(), error = j.Error });
});

app.MapPost("/api/chat", async (ChatDto dto, ChatService chat, CancellationToken ct) =>
{
    var r = await chat.AskAsync(dto.Question, dto.Folder, ct);
    return Results.Ok(new { answer = r.Answer, sources = r.Sources, toolCalls = r.ToolCalls });
});

app.MapGet("/api/folders", async (StorageClient storage, CancellationToken ct) =>
    Results.Ok(await storage.ListFoldersAsync(ct)));

// Pobranie pojedynczego pliku ze Storage (po id) — strumień z usługi Storage.
app.MapGet("/api/storage/download", async (string id, StorageClient storage, CancellationToken ct) =>
{
    var node = await storage.GetNodeAsync(id, ct);
    if (node == null) return Results.NotFound("Plik nie istnieje.");
    var s = await storage.DownloadAsync(id, ct);
    return Results.Stream(s, "application/octet-stream", node.Name, enableRangeProcessing: false);
});

// Pobranie całego folderu spakowanego do .zip (po id). Zawartość pobierana ze Storage po id.
app.MapGet("/api/storage/download-folder", async (string id, StorageClient storage, CancellationToken ct) =>
{
    var zip = await storage.DownloadFolderZipAsync(id, ct);
    string name;
    if (id == "root") name = "storage";
    else { var node = await storage.GetNodeAsync(id, ct); name = node?.Name ?? "folder"; }
    // DeleteOnClose: plik tymczasowy znika po wysłaniu odpowiedzi.
    var fs = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
        FileOptions.Asynchronous | FileOptions.DeleteOnClose);
    return Results.File(fs, "application/zip", name + ".zip");
});

app.MapGet("/healthz", async (LlmClient llm, AppDbContext db, Microsoft.Extensions.Options.IOptions<AppOptions> ao, CancellationToken ct) =>
{
    bool llmOk = await llm.PingAsync(ct);
    bool dbOk; try { dbOk = await db.Database.CanConnectAsync(ct); } catch { dbOk = false; }
    return Results.Ok(new { status = "ok", mode = ao.Value.Mode, db = dbOk, llm = llmOk });
});

app.Run();

record RegisterDto(string FileId, string SourceName, string? Folder, string? AudioNode);
record ChatDto(string Question, string? Folder);
