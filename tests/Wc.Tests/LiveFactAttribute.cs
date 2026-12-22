using Xunit;

namespace Wc.Tests;

/// <summary>
/// Opt-in test that mutates the real system. Without the environment flag the runner
/// reports it as SKIPPED (not as passed), so "N passed" only counts what really ran.
/// </summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute(string envVar)
    {
        if (Environment.GetEnvironmentVariable(envVar) != "1")
            Skip = $"opt-in live test: set {envVar}=1 to run";
        else if (envVar == "WC_RUN_SYSTEM_TESTS" && !Wc.Core.Platform.NativeProcess.IsElevated())
            Skip = "system test requires an elevated test host";
        else if (envVar == "WC_RUN_LIVE_TESTS" && Wc.Core.Platform.NativeProcess.IsElevated())
            Skip = "profile tests require an unprivileged test host";
    }
}
