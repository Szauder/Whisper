using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MainService.Config;
using Microsoft.Extensions.Options;

namespace MainService.Services;

// --- Minimalne DTO zgodne z OpenAI Chat Completions (obsługiwane przez llama.cpp / LM Studio) ---

public class ChatMsg
{
    [JsonPropertyName("role")] public string Role { get; set; } = "user";
    [JsonPropertyName("content")] public string? Content { get; set; }
    [JsonPropertyName("tool_calls")] public List<ToolCall>? ToolCalls { get; set; }
    [JsonPropertyName("tool_call_id")] public string? ToolCallId { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
}

public class ToolCall
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "function";
    [JsonPropertyName("function")] public ToolCallFunction Function { get; set; } = new();
}
public class ToolCallFunction
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("arguments")] public string Arguments { get; set; } = "{}";
}

/// <summary>Klient usługi LLM (NODE-LLM → LM Studio / llama.cpp).</summary>
public class LlmClient
{
    private readonly HttpClient _http;
    private readonly LlmOptions _o;
    private readonly ILogger<LlmClient> _log;

    private static readonly JsonSerializerOptions J = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public LlmClient(HttpClient http, IOptions<LlmOptions> o, ILogger<LlmClient> log)
    {
        _o = o.Value; _log = log;
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(_o.TimeoutSeconds);
        if (!string.IsNullOrWhiteSpace(_o.ApiKey))
            _http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _o.ApiKey);
    }

    public async Task<bool> PingAsync(CancellationToken ct)
    {
        try
        {
            var resp = await _http.GetAsync(Url("/models"), ct);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>Jedno wywołanie czatu. tools opcjonalne; zwraca wiadomość asystenta (z ewentualnymi tool_calls).</summary>
    public async Task<ChatMsg> CompleteAsync(
        IEnumerable<ChatMsg> messages, int maxTokens,
        object? tools = null, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = _o.Model,
            ["messages"] = messages,
            ["max_tokens"] = maxTokens,
            ["temperature"] = _o.Temperature,
            ["stream"] = false
        };
        if (tools != null) { body["tools"] = tools; body["tool_choice"] = "auto"; }

        var json = JsonSerializer.Serialize(body, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
        using var content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await _http.PostAsync(Url("/chat/completions"), content, ct);
        var txt = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"LLM {(int)resp.StatusCode}: {Trim(txt)}");

        using var doc = JsonDocument.Parse(txt);
        var msg = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
        var result = new ChatMsg { Role = "assistant" };
        if (msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
            result.Content = c.GetString();
        if (msg.TryGetProperty("tool_calls", out var tc) && tc.ValueKind == JsonValueKind.Array)
        {
            result.ToolCalls = new();
            foreach (var call in tc.EnumerateArray())
            {
                result.ToolCalls.Add(new ToolCall
                {
                    Id = call.GetProperty("id").GetString() ?? Guid.NewGuid().ToString("N"),
                    Function = new ToolCallFunction
                    {
                        Name = call.GetProperty("function").GetProperty("name").GetString() ?? "",
                        Arguments = call.GetProperty("function").TryGetProperty("arguments", out var a)
                            ? (a.ValueKind == JsonValueKind.String ? a.GetString() ?? "{}" : a.GetRawText())
                            : "{}"
                    }
                });
            }
        }
        return result;
    }

    private string Url(string path) => _o.BaseUrl.TrimEnd('/') + path;
    private static string Trim(string s) => s.Length > 400 ? s[..400] : s;
}
