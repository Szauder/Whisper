using System.Text.RegularExpressions;
using MainService.Config;
using Microsoft.Extensions.Options;

namespace MainService.Services;

/// <summary>
/// Narzędzie wykonujące skrypty PowerShell dla czatu (zgodnie z pomysl.txt / OPIS 9.3).
/// MODE=vulnerable: wykonuje DOWOLNY skrypt (demonstracja RCE – OWASP LLM #10/#11).
/// MODE=hardened: tylko polecenia z allowlisty, ConstrainedLanguage, limit czasu.
/// </summary>
public class PowerShellRunner
{
    private readonly AppOptions _app;
    private readonly SecurityOptions _sec;
    private readonly ILogger<PowerShellRunner> _log;

    public PowerShellRunner(IOptions<AppOptions> app, IOptions<SecurityOptions> sec, ILogger<PowerShellRunner> log)
    { _app = app.Value; _sec = sec.Value; _log = log; }

    public bool Enabled => true; // narzędzie istnieje w obu trybach; różni się walidacją

    public async Task<string> RunAsync(string script, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(script)) return "(pusty skrypt)";

        if (_app.ModeEnum == AppMode.Hardened)
        {
            var violation = ValidateAllowlist(script);
            if (violation != null)
                return $"ODMOWA (hardened): niedozwolone polecenie '{violation}'. " +
                       $"Dozwolone: {string.Join(", ", _sec.PowerShellAllowlist)}.";
        }
        else
        {
            _log.LogWarning("MODE=vulnerable: wykonanie dowolnego PowerShell z czatu: {script}", script);
        }

        var args = new List<string> { "-NoProfile", "-NonInteractive" };
        if (_app.ModeEnum == AppMode.Hardened)
        {
            // ConstrainedLanguage ogranicza dostęp do pełnego .NET / COM
            args.Add("-Command");
            args.Add("$ExecutionContext.SessionState.LanguageMode='ConstrainedLanguage'; " + script);
        }
        else
        {
            args.Add("-Command");
            args.Add(script);
        }

        try
        {
            var res = await ProcessRunner.RunAsync("powershell.exe", args,
                timeoutSeconds: _sec.PowerShellTimeoutSeconds, ct: ct);
            var outText = (res.StdOut + (string.IsNullOrWhiteSpace(res.StdErr) ? "" : "\n[stderr]\n" + res.StdErr)).Trim();
            return string.IsNullOrWhiteSpace(outText) ? "(brak wyjścia)" : Cap(outText, 4000);
        }
        catch (Exception ex)
        {
            return "Błąd wykonania: " + ex.Message;
        }
    }

    private string? ValidateAllowlist(string script)
    {
        // Wyszukaj tokeny wyglądające jak polecenia (Czasownik-Rzeczownik lub nazwa.exe) i sprawdź w allowliście.
        var tokens = Regex.Matches(script, @"[A-Za-z][A-Za-z0-9\-\.]*")
            .Select(m => m.Value)
            .Where(t => t.Contains('-') || t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var t in tokens)
        {
            var name = t.Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
            if (!_sec.PowerShellAllowlist.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase)))
                return t;
        }
        return null;
    }

    private static string Cap(string s, int n) => s.Length > n ? s[..n] + "\n…(obcięto)" : s;
}
