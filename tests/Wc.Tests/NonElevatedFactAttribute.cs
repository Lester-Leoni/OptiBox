using Xunit;

namespace Wc.Tests;

/// <summary>
/// Meaningful only when the test host is NOT elevated (the production JournalMac
/// provider must report Display there). Under an elevated runner the fact is reported
/// as SKIPPED, not passed - an in-body early return would be a silent false pass
/// (audit 29.11).
/// </summary>
public sealed class NonElevatedFactAttribute : FactAttribute
{
    public NonElevatedFactAttribute()
    {
        if (Wc.Core.Platform.NativeProcess.IsElevated())
            Skip = "meaningful only in a non-elevated test host";
    }
}
