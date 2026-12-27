namespace Wc.Core;

/// <summary>Well-known data folders. Overridable root keeps tests off the real profile.
/// M-12: the default root follows the TARGET user (UserContext) - when the agent is
/// elevated with another account's credentials, journal and backups land in the caller's
/// profile, not the administrator's.</summary>
public static class WcPaths
{
    public static string DefaultRoot => Path.Combine(Platform.UserContext.LocalAppData, "OptiBox");

    public static string JournalDir(string? root = null) => Path.Combine(root ?? DefaultRoot, "Journal");
    public static string BackupsDir(string? root = null) => Path.Combine(root ?? DefaultRoot, "Backups");
    public static string AuditDir(string? root = null) => Path.Combine(root ?? DefaultRoot, "Audit");

    /// <summary>Persisted cleaning scans (A4): the UI executes exactly the plan it has
    /// seen - the scan survives across agent processes, keyed by session id.</summary>
    public static string CleanScansDir(string? root = null) => Path.Combine(root ?? DefaultRoot, "CleanScans");

    /// <summary>Program-data logs (audit M-1): diagnostics never live in the shared %TEMP%
    /// where any local process can pre-create or swap the file (symlink planting).</summary>
    public static string LogDir(string? root = null) => Path.Combine(root ?? DefaultRoot, "Logs");

    public static string EnsureLogDir()
    {
        var dir = LogDir();
        Platform.SafeFileOps.EnsureSafeDirectory(dir);
        return dir;
    }
}
