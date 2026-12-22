using System.Diagnostics;

namespace Wc.Core.Platform;

/// <summary>Bounded child-process probe (audit M-3): output is drained asynchronously
/// so a full pipe cannot deadlock, the wait has a real timeout, and an overrun child is
/// killed. The old ReadToEnd-then-WaitForExit pattern made every timeout unreachable.</summary>
public static class ProcessProbe
{
    public static string? Run(string fileName, string arguments, int timeoutMs) =>
        RunWithExit(fileName, arguments, timeoutMs)?.Output;

    /// <summary>Same bounded probe, but the exit code is kept: callers that ask "did the
    /// child succeed" (registry query / export) must never read ExitCode of a process that
    /// may still be running (audit M-3). Null = could not start or the timeout fired (the
    /// child is killed first). stderr is drained too: an unread pipe can deadlock.</summary>
    public static (int ExitCode, string Output)? RunWithExit(string fileName, string arguments, int timeoutMs) =>
        RunWithExitCore(fileName, psi => psi.Arguments = arguments, timeoutMs);

    public static (int ExitCode, string Output)? RunWithExit(
        string fileName, IReadOnlyList<string> arguments, int timeoutMs,
        IReadOnlyDictionary<string, string>? environment = null) =>
        RunWithExitCore(fileName, psi =>
        {
            foreach (var arg in arguments) psi.ArgumentList.Add(arg);
            if (environment is not null)
                foreach (var (k, v) in environment) psi.Environment[k] = v;
        }, timeoutMs);

    private static (int ExitCode, string Output)? RunWithExitCore(
        string fileName, Action<ProcessStartInfo> configure, int timeoutMs)
    {
        if (timeoutMs <= 0) return null;
        try
        {
            using var deadline = new CancellationTokenSource(timeoutMs);
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            configure(psi);
            using var proc = new Process { StartInfo = psi };
            if (!proc.Start()) return null;
            try
            {
                // An exited parent can leave its stdout/stderr handles in a child.
                // Bound waiting for EOF by the SAME deadline as waiting for exit.
                var output = proc.StandardOutput.ReadToEndAsync(deadline.Token);
                var errors = proc.StandardError.ReadToEndAsync(deadline.Token);
                var completedOutput = AwaitCompletion(output, errors, proc.WaitForExitAsync(deadline.Token), deadline.Token);
                return (proc.ExitCode, completedOutput);
            }
            catch
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* already exited / unavailable */ }
                return null;
            }
        }
        catch
        {
            return null;
        }
    }
    // All three signals belong to one timeout, including pipe EOF after process exit.
    internal static string AwaitCompletion(Task<string> output, Task<string> errors, Task exit, CancellationToken deadline)
    {
        Task.WhenAll(output, errors, exit).WaitAsync(deadline).GetAwaiter().GetResult();
        return output.GetAwaiter().GetResult();
    }
}
