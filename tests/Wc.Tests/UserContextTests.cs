using Microsoft.Win32;
using Wc.Core.Changes;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Platform;
using Wc.Core.Primitives;
using Xunit;

namespace Wc.Tests;

[CollectionDefinition("UserContext", DisableParallelization = true)]
public sealed class UserContextCollection;

/// <summary>Standard user + admin credentials: HKCU and profile paths must follow the
/// CALLER, not the elevated administrator. Static state - runs serially.</summary>
[Collection("UserContext")]
public sealed class UserContextTests : IDisposable
{
    public void Dispose() => UserContext.SetForTests(null, null);

    [Fact]
    public void TryRedirect_SameAccount_IsNoOp()
    {
        Assert.False(UserContext.TryRedirect(UserContext.CurrentProcessSid(), out _));
        Assert.False(UserContext.IsRedirected);
    }

    [Theory]
    [InlineData("S-1-5-18")]                       // SYSTEM: never a target
    [InlineData("not-a-sid")]
    [InlineData("S-1-13-1-2-3")]                   // unknown authority: still invalid
    [InlineData("S-1-5-21-1-2-3-1001\\..\\evil")]
    public void TryRedirect_InvalidSid_FailsClosed(string sid)
    {
        Assert.Throws<InvalidOperationException>(() => UserContext.TryRedirect(sid, out _));
        Assert.False(UserContext.IsRedirected);
    }

    [Fact]
    public void TryRedirect_EntraSid_PassesSidValidation()
    {
        // audit A7: S-1-12-1-* (Entra ID) users are redirected like local ones. Without a
        // logged-on hive it must fail on the HIVE check - proving the SID format passed.
        var entra = "S-1-12-1-1234567890-1234567890-1234567890-1234567890";
        var ex = Assert.Throws<InvalidOperationException>(() => UserContext.TryRedirect(entra, out _));
        Assert.Contains("hive", ex.Message, StringComparison.Ordinal);
        Assert.False(UserContext.IsRedirected);
    }

    [Fact]
    public void TryRedirect_UserNotLoggedOn_FailsClosed()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => UserContext.TryRedirect("S-1-5-21-111111111-222222222-333333333-4242", out _));
        Assert.Contains("not loaded", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Redirected_HkcuWrite_LandsInHkeyUsersSidHive()
    {
        // Redirect to our OWN SID: HKEY_USERS\<sid> is physically the same hive as HKCU,
        // so a write through the redirected mapping must be visible through plain HKCU.
        var sid = UserContext.CurrentProcessSid();
        var sub = $@"SOFTWARE\OptiBoxTests_{Guid.NewGuid():N}";
        UserContext.SetForTests(sid, null);
        try
        {
            var (hive, mapped) = RegistryPath.Parse($@"HKCU:\{sub}");
            Assert.Equal(RegistryHive.Users, hive);
            Assert.StartsWith(sid + "\\", mapped, StringComparison.Ordinal);

            var change = new RegistryService().Write(new ChangeSet(), $@"HKCU:\{sub}", "Flag", RegistryValueKind.DWord, "7");
            Assert.Equal(ChangeKind.Change, change.Kind);
            Assert.Equal(RevertOutcome.Restored, change.Revert!.Revert());
            UserContext.SetForTests(null, null);

            using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            // item 15: the revert also deleted the empty key shell created by the apply
            using var key = hkcu.OpenSubKey(sub);
            Assert.True(key is null || key.GetValue("Flag") is null,
                "value reverted; an empty shell key may legitimately be gone");
        }
        finally
        {
            UserContext.SetForTests(null, null);
            using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            hkcu.DeleteSubKeyTree(sub, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Redirected_ProfileVariables_FollowTargetProfile()
    {
        var fake = Path.Combine(Path.GetTempPath(), "wc-fake-profile");
        UserContext.SetForTests("S-1-5-21-1-2-3-1001", fake);
        Assert.Equal(Path.Combine(fake, "AppData", "Local", "x"), PathResolver.Resolve("${LOCALAPPDATA}/x"));
        Assert.Equal(Path.Combine(fake, "AppData", "Roaming", "x"), PathResolver.Resolve("${APPDATA}/x"));
        Assert.Equal(Path.Combine(fake, "AppData", "Local", "Temp"), PathResolver.Resolve("${TMPDIR}"));
        Assert.Equal(Path.Combine(fake, "Documents"), PathResolver.Resolve("${HOME}/Documents"));
        // the target's own profile roots are protected like ours
        Assert.False(DeletionPathPolicy.IsAllowed(fake, out _));
        Assert.False(DeletionPathPolicy.IsAllowed(Path.Combine(fake, "AppData", "Local"), out _));
    }

    [Fact]
    public void Redirected_AppxRemoval_IsRefusedHonestly()
    {
        UserContext.SetForTests("S-1-5-21-1-2-3-1001", null);
        var change = new AppxService().Remove(new ChangeSet(), "Microsoft.BingNews");
        Assert.Equal(ChangeKind.Refused, change.Kind);
    }

    [Fact]
    public void BrokerArguments_CarryCallerSid()
    {
        var args = BrokerJobRunner.BuildArguments(@"C:\x", new string('A', 64));
        Assert.Contains($"{UserContext.SidArg} {UserContext.CurrentProcessSid()}", args, StringComparison.Ordinal);
    }

    [Fact]
    public void DataFolders_FollowTargetProfile()
    {
        // audit M-12: journal and backups must land in the CALLER's profile when the
        // agent is elevated with another account's credentials, not in the admin's
        var fake = Path.Combine(Path.GetTempPath(), "wc-fake-profile");
        UserContext.SetForTests("S-1-5-21-1-2-3-1001", fake);
        try
        {
            Assert.Equal(Path.Combine(fake, "AppData", "Local", "OptiBox"), Wc.Core.WcPaths.DefaultRoot);
            Assert.Equal(Path.Combine(fake, "AppData", "Local", "OptiBox", "Journal"), Wc.Core.WcPaths.JournalDir());
            Assert.Equal(Path.Combine(fake, "AppData", "Local", "OptiBox", "Backups"), Wc.Core.WcPaths.BackupsDir());
        }
        finally
        {
            UserContext.SetForTests(null, null);
        }
    }
}
