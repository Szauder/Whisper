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

var appOpts = builder.Configuration.GetSection(AppOptions.Section).Get<AppOptions>() ?? new AppOptions();
var nodeOpts = builder.Configuration.GetSection(NodesOptions.Section).Get<NodesOptions>() ?? new NodesOptions();

// --- Foldery danych (usługa główna): storage (nagrania + transkrypcje) oraz baza SQLite ---
Directory.CreateDirectory(Path.GetFullPath(appOpts.StoragePath));
var dbDir = Path.GetDirectoryName(Path.GetFullPath(
    appOpts.Database.Replace("Data Source=", "", StringComparison.OrdinalIgnoreCase).Trim()));
if (!string.IsNullOrEmpty(dbDir)) Directory.CreateDirectory(dbDir);

// --- Baza danych (EF Core SQLite) ---
builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite(appOpts.Database));

// --- Blazor ---
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

// --- Magistrala i usługi ---
builder.Services.AddSingleton<JobBus>();
builder.Services.AddSingleton<SearchIndex>();
builder.Services.AddSingleton<TranscriptStore>();
builder.Services.AddSingleton<AudioIngestService>();
builder.Services.AddSingleton<WhisperService>();
builder.Services.AddSingleton<PowerShellRunner>();

// Transkrypcja: lokalny whisper.cpp albo zdalna usługa NODE-AUDIO (proxy-audio) po HTTP.
// Decyduje konfiguracja Nodes:AudioUrl — ustawiona => proxy, pusta => lokalnie.
if (!string.IsNullOrWhiteSpace(nodeOpts.AudioUrl))
{
    builder.Services.AddHttpClient<ITranscriber, AudioProxyClient>();
    Console.WriteLine($"[Nodes] Transkrypcja przez proxy-audio: {nodeOpts.AudioUrl}");
}
else
{
    builder.Services.AddSingleton<ITranscriber>(sp => sp.GetRequiredService<WhisperService>());
    Console.WriteLine("[Nodes] Transkrypcja lokalna (whisper.cpp w procesie usługi głównej).");
}

builder.Services.AddHttpClient<LlmClient>();
builder.Services.AddScoped<SummaryService>();
builder.Services.AddScoped<RecordingService>();
builder.Services.AddScoped<ChatService>();
builder.Services.AddHostedService<PipelineWorker>();

var app = builder.Build();

// --- Inicjalizacja schematu (DB + FTS) ---
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    scope.ServiceProvider.GetRequiredService<SearchIndex>().EnsureSchema();
    scope.ServiceProvider.GetRequiredService<TranscriptStore>(); // tworzy folder storage
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStaticFiles();
app.UseAntiforgery();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

// ==================== API HTTP (kontrakty z OPIS sekcja 7.2) ====================

// NODE-AUDIO: ciężki plik trafia bezpośrednio tutaj (nie przez RabbitMQ ani logikę główną).
app.MapPost("/api/audio/files", async (HttpRequest req, AudioIngestService ingest, CancellationToken ct) =>
{
    if (!req.HasFormContentType) return Results.BadRequest("Wymagany multipart/form-data.");
    var form = await req.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file == null) return Results.BadRequest("Brak pola 'file'.");
    await using var s = file.OpenReadStream();
    var r = await ingest.SaveAsync(s, file.FileName, ct);
    return Results.Ok(new { fileId = r.FileId, checksum = r.Checksum, size = r.Size, sourceName = r.SourceName });
}).DisableAntiforgery();

// Rejestracja nagrania + publikacja TranscribeJob.
app.MapPost("/api/recordings", async (RegisterDto dto, AudioIngestService ingest, RecordingService recs, CancellationToken ct) =>
{
    // dto musi wskazywać istniejący plik w incoming (po uploadzie). Dla uproszczenia API przyjmuje ścieżkę fileId→plik.
    var path = Directory.EnumerateFiles(ingest.IncomingDir, "*", SearchOption.AllDirectories)
        .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).StartsWith(dto.FileId) ||
                             Path.GetFileName(f) == dto.SourceName);
    if (path == null) return Results.NotFound("Nie znaleziono wgranego pliku dla podanego fileId/sourceName.");
    var fi = new FileInfo(path);
    var ing = new IngestResult(dto.FileId, "", fi.Length, dto.SourceName, path);
    var rec = await recs.RegisterAsync(ing, dto.Folder ?? "/", dto.AudioNode ?? "local", ct);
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

app.MapGet("/api/folders", (TranscriptStore store) => Results.Ok(store.ListFolders()));

app.MapGet("/healthz", async (LlmClient llm, AppDbContext db, Microsoft.Extensions.Options.IOptions<AppOptions> ao, CancellationToken ct) =>
{
    bool llmOk = await llm.PingAsync(ct);
    bool dbOk; try { dbOk = await db.Database.CanConnectAsync(ct); } catch { dbOk = false; }
    return Results.Ok(new { status = "ok", mode = ao.Value.Mode, db = dbOk, llm = llmOk });
});

app.Run();

record RegisterDto(string FileId, string SourceName, string? Folder, string? AudioNode);
record ChatDto(string Question, string? Folder);
