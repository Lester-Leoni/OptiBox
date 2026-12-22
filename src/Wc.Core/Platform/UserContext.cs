using System.Security.Principal;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Wc.Core.Platform;

/// <summary>
/// Whose "current user" the agent works for.
///
/// Normally the elevated agent runs as the same account as the UI and nothing changes.
/// But a STANDARD user who types an administrator's password into the UAC prompt gets an
/// agent running as THAT administrator: HKCU, %LOCALAPPDATA%, %TEMP% would silently be the
/// admin's, so privacy tweaks and cleaning would hit the wrong profile.
///
/// The UI passes its own SID on the agent command line (fixed at UAC time). The agent
/// trusts nothing else: it checks the SID format, requires the user's hive to be loaded
/// (= the user is logged on) and reads the profile folder from the machine ProfileList.
/// Then HKCU:\ maps to HKEY_USERS\&lt;SID&gt; and the profile variables to that profile.
/// </summary>
public static partial class UserContext
{
    public const string SidArg = "--user-sid";

    /// <summary>Target user's SID when it differs from the process account, else null.</summary>
    public static string? TargetSid { get; private set; }

    /// <summary>Target user's profile folder (C:\Users\name) when redirected, else null.</summary>
    public static string? TargetProfileDir { get; private set; }

    public static bool IsRedirected => TargetSid is not null;

    public static string CurrentProcessSid()
    {
        using var id = WindowsIdentity.GetCurrent();
        return id.User?.Value ?? "";
    }

    // A7: S-1-5-21-* = classic local/domain accounts, S-1-12-1-* = Entra ID (Azure AD)
    // users - their ProfileList hives look the same, so redirection must accept both.
    [GeneratedRegex(@"^S-1-(5-21(-\d{1,10}){3,5}|12(-\d{1,10}){2,16})$")]
    private static partial Regex UserSidPattern();

    /// <summary>Activates redirection for <paramref name="sid"/> if it is a different, logged-on
    /// local/domain user. Returns false (and changes nothing) when it is the same account.</summary>
    public static bool TryRedirect(string sid, out string reason)
    {
        reason = "";
        if (string.Equals(sid, CurrentProcessSid(), StringComparison.OrdinalIgnoreCase))
            return false; // same account: nothing to redirect
        if (!UserSidPattern().IsMatch(sid))
            throw new InvalidOperationException($"invalid user SID: {sid}");

        using var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
        using (var hive = users.OpenSubKey(sid))
            if (hive is null)
                throw new InvalidOperationException($"user hive is not loaded (user not logged on): {sid}");

        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var prof = hklm.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}");
        var dir = prof?.GetValue("ProfileImagePath") as string;
        if (string.IsNullOrWhiteSpace(dir))
            throw new InvalidOperationException($"no profile folder registered for {sid}");
        dir = Environment.ExpandEnvironmentVariables(dir);
        if (!Directory.Exists(dir))
            throw new InvalidOperationException($"profile folder does not exist: {dir}");

        TargetSid = sid;
        TargetProfileDir = Path.TrimEndingDirectorySeparator(dir);
        reason = $"working for {sid} ({TargetProfileDir})";
        return true;
    }

    /// <summary>Test hook: force redirection to an explicit SID/profile (no validation).</summary>
    internal static void SetForTests(string? sid, string? profileDir)
    {
        TargetSid = sid;
        TargetProfileDir = profileDir;
    }

    /// <summary>Opens the target user's registry root (HKCU or HKEY_USERS\SID).
    /// item 19: read-only checks should pass writable:false - opening for write when the
    /// caller only reads turns an honest AccessDenied into an unnecessary requirement.</summary>
    public static RegistryKey OpenUserRoot(bool writable = true)
    {
        if (TargetSid is null)
            return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
        return users.OpenSubKey(TargetSid, writable: writable)
               ?? throw new InvalidOperationException($"user hive is not loaded: {TargetSid}");
    }

    /// <summary>Profile-relative folders; standard layout (folder redirection is not followed).</summary>
    public static string UserProfile => TargetProfileDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string LocalAppData => TargetProfileDir is null
        ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        : Path.Combine(TargetProfileDir, "AppData", "Local");
    public static string RoamingAppData => TargetProfileDir is null
        ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
        : Path.Combine(TargetProfileDir, "AppData", "Roaming");
    public static string TempDir => TargetProfileDir is null
        ? Path.TrimEndingDirectorySeparator(Path.GetTempPath())
        : Path.Combine(TargetProfileDir, "AppData", "Local", "Temp");
}
