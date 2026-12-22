using System.Diagnostics;
using Wc.Core.Platform;
using Xunit;

namespace Wc.Tests;

/// <summary>Audit M-3: probe timeouts must actually work. The old
/// ReadToEnd-then-WaitForExit pattern blocked on ReadToEnd first, so a hung child froze
/// the caller forever. ProcessProbe drains asynchronously and kills on overrun.</summary>
public sealed class ProcessProbeTests
{
    [Fact]
    public void Probe_CompletesWhenFast()
    {
        var output = ProcessProbe.Run("powershell.exe", "-NoProfile -Command \"Write-Output WC-OK\"", 30_000);
        Assert.NotNull(output);
        Assert.Contains("WC-OK", output, StringComparison.Ordinal);
    }

    [Fact]
    public void RunWithExit_KeepsExitCode_AndReportsFailure()
    {
        // audit S7: "did the child succeed" must come from a WAITED exit code - reading
        // ExitCode after a timeout returns a value of a process that may still be running
        // (that is how a failed exporting reg.exe was counted as a successful backup).
        var probe = ProcessProbe.RunWithExit("cmd.exe", "/c echo WC-EXIT & exit /b 3", 20_000);
        Assert.NotNull(probe);
        Assert.Equal(3, probe!.Value.ExitCode);
        Assert.Contains("WC-EXIT", probe.Value.Output, StringComparison.Ordinal);

        Assert.Null(ProcessProbe.RunWithExit("wc-no-such-child-" + Guid.NewGuid().ToString("N"), "", 5_000));
    }

    [Fact]
    public void Probe_HungChild_IsKilledAtTimeout()
    {
        var sw = Stopwatch.StartNew();
        var output = ProcessProbe.Run("powershell.exe",
            "-NoProfile -Command \"Start-Sleep -Seconds 60; Write-Output NEVER\"", 2_000);
        sw.Stop();

        Assert.Null(output);
        // well past the 2 s timeout (child start overhead) but nowhere near the 60 s hang
        Assert.True(sw.Elapsed >= TimeSpan.FromSeconds(2), $"returned too early: {sw.Elapsed}");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), $"timeout did not fire: {sw.Elapsed}");
    }
}
