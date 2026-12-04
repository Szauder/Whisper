using System.Diagnostics;
using System.Text;

namespace MainService.Services;

public record ProcResult(int ExitCode, string StdOut, string StdErr);

public static class ProcessRunner
{
    public static async Task<ProcResult> RunAsync(
        string file, IEnumerable<string> args, int timeoutSeconds,
        string? workingDir = null, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = file,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDir ?? Environment.CurrentDirectory
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = new Process { StartInfo = psi };
        var sb = new StringBuilder();
        var eb = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) eb.AppendLine(e.Data); };

        if (!p.Start())
            throw new InvalidOperationException($"Nie udało się uruchomić procesu: {file}");

        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await p.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(true); } catch { /* ignore */ }
            throw new TimeoutException($"Proces '{Path.GetFileName(file)}' przekroczył limit {timeoutSeconds}s.");
        }
        return new ProcResult(p.ExitCode, sb.ToString(), eb.ToString());
    }
}
