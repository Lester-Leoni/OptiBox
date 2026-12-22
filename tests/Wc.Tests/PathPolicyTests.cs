using Wc.Core.Catalog;
using Wc.Core.Clean;
using Xunit;

namespace Wc.Tests;

/// <summary>Audit M-8 + M-9: the string-form policy bypasses are closed and the catalog
/// validator area rules are mirrored by runtime defense.</summary>
public sealed class PathPolicyTests
{
    // ---------------- M-8: string forms that Win32 resolves to protected subtrees ----------------

    [Theory]
    [InlineData(@"C:\Windows.\x")]          // trailing dot: Win32 opens C:\Windows\x
    [InlineData(@"C:\Windows \x")]          // trailing space: same target
    [InlineData(@"C:\Users\ADMINI~1\x")]    // 8.3 short name
    [InlineData(@"C:\PROGRA~1\x")]          // 8.3 short name
    [InlineData(@"C:\Windows.\")]           // the subtree root itself via trailing dot
    public void Policy_StringFormBypasses_AreRejected(string path)
    {
        Assert.False(DeletionPathPolicy.IsAllowed(path, out var reason));
        Assert.Contains("8.3", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"C:\Windows\Temp")]                    // known internal target
    [InlineData(@"C:\ProgramData\OptiBox")]         // ordinary folder
    [InlineData(@"C:\Users\tester\AppData\Local\Temp")] // ordinary folder
    public void Policy_LegitimatePaths_StillAllowed(string path)
    {
        Assert.True(DeletionPathPolicy.IsAllowed(path, out _));
    }

    // ---------------- M-9: sensitive final segments are denied at runtime ----------------

    [Theory]
    [InlineData(@"C:\Users\tester\AppData\Local\Google\Chrome\User Data\Default\Cookies")]
    [InlineData(@"C:\Users\tester\AppData\Local\Google\Chrome\User Data\Default\Login Data")]
    [InlineData(@"C:\Users\tester\Documents")]
    [InlineData(@"C:\Users\tester\Downloads\Archive\cookies.sqlite")]
    public void Policy_SensitiveFinalSegments_AreRejected(string path)
    {
        Assert.False(DeletionPathPolicy.IsAllowed(path, out var reason));
        Assert.Contains("sensitive", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void CatalogCleaningRules_NeverTargetSensitiveSegments()
    {
        // runtime mirror of the validator's deny list: no committed cleaning rule may
        // end in a sensitive segment (defense in depth for the M-9 hand-edit risk)
        foreach (var rule in CleanRuleStore.LoadEmbedded().Entries)
            foreach (var tp in rule.Paths)
            {
                var last = tp.Path.Split('/', '\\').LastOrDefault(s => s.Length > 0);
                Assert.False(DeletionPathPolicy.SensitiveFinalSegments.Contains(last ?? ""),
                    $"{rule.Id}: final segment '{last}' is sensitive data");
            }
    }
}
