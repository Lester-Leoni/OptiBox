using Microsoft.Win32;

namespace Wc.Core.Startup;

public sealed record StartupEntry(string Name, string Command, string Source, bool Enabled, string ApprovedPath);

/// <summary>
/// Read-only enumeration of Run entries and Startup folders with their
/// StartupApproved state. Toggling is done by
/// writing the approved-value through RegistryService (journal-first, revertable);
/// commands are NEVER deleted on disable (Kudu lesson: re-enable from the stored value).
/// Packaged startup tasks remain managed by Windows Settings.
/// </summary>
public static class StartupService
{
    public const string RunSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    public const string ApprovedSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    // item 26: 32-bit programs write their autostart into the Wow6432Node view of HKLM -
    // without this branch their entries are invisible to the startup page.
    // Audit S3: Windows parks the APPROVAL of a 32-bit entry in StartupApproved\Run32
    // (the old Wow6432Node\...\StartupApproved\Run key does not exist on Windows and
    // nothing reads it - writing there was a silent no-op that read back as success).
    public const string RunSubKeyWow64 = @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Run";
    public const string ApprovedSubKey32 = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
    public const string ApprovedFolderSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

    /// <summary>Label is what the UI shows; Prefix is the PowerShell-style hive path the
    /// elevated toggle is allowed to write ("HKCU"/"HKLM") - they differ for the 32-bit
    /// views, and using the label as the prefix made the old guard refuse every toggle.</summary>
    private sealed record HiveSpec(RegistryHive Hive, string Label, string Prefix, string RunKey, string ApprovedKey);

    private static readonly HiveSpec[] Hives =
    [
        new(RegistryHive.CurrentUser, "HKCU", "HKCU", RunSubKey, ApprovedSubKey),
        new(RegistryHive.CurrentUser, "HKCU-Wow64", "HKCU", RunSubKeyWow64, ApprovedSubKey32),
        new(RegistryHive.LocalMachine, "HKLM", "HKLM", RunSubKey, ApprovedSubKey),
        new(RegistryHive.LocalMachine, "HKLM-Wow64", "HKLM", RunSubKeyWow64, ApprovedSubKey32),
    ];

    public static List<StartupEntry> Enumerate()
    {
        var result = new List<StartupEntry>();
        foreach (var spec in Hives) result.AddRange(EnumerateHive(spec));
        result.AddRange(EnumerateFolder(common: false));
        result.AddRange(EnumerateFolder(common: true));
        return result;
    }

    private static IEnumerable<StartupEntry> EnumerateFolder(bool common)
    {
        var folder = StartupFolder(common);
        if (folder is null) yield break;
        string[] files;
        try { files = Directory.GetFiles(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        var prefix = common ? "HKLM" : "HKCU";
        using var root = RegistryKey.OpenBaseKey(common ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, RegistryView.Registry64);
        using var approved = root.OpenSubKey(ApprovedFolderSubKey);
        foreach (var file in files.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!IsStartupFile(file)) continue;
            var name = Path.GetFileName(file);
            yield return new StartupEntry(name, file,
                common ? Loc.Tr("Общая папка") : Loc.Tr("Папка пользователя"),
                IsEnabledByApproval(approved?.GetValue(name)), $@"{prefix}:\{ApprovedFolderSubKey}");
        }
    }

    internal static bool IsEnabledByApproval(object? value) =>
        value is not byte[] { Length: > 0 } bytes || (bytes[0] & 1) == 0;

    private static string? StartupFolder(bool common)
    {
        if (!common && Platform.UserContext.IsRedirected) return null;
        var path = Environment.GetFolderPath(common ? Environment.SpecialFolder.CommonStartup : Environment.SpecialFolder.Startup);
        return Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)
            && Directory.Exists(path) && !Platform.SafeFileOps.IsReparsePoint(path) ? path : null;
    }

    private static bool IsStartupFile(string path)
    {
        const FileAttributes excluded = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System;
        try { return (File.GetAttributes(path) & excluded) == 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static IEnumerable<StartupEntry> EnumerateHive(HiveSpec spec)
    {
        var approvedPath = $@"{spec.Prefix}:\{spec.ApprovedKey}";
        RegistryKey? root = null;
        try
        {
            root = RegistryKey.OpenBaseKey(spec.Hive, RegistryView.Registry64);
            using var run = root.OpenSubKey(spec.RunKey);
            if (run is null) yield break;
            using var approved = root.OpenSubKey(spec.ApprovedKey);

            foreach (var name in run.GetValueNames())
            {
                var command = run.GetValue(name) as string ?? "";
                var enabled = IsEnabledByApproval(approved?.GetValue(name));
                yield return new StartupEntry(name, command, spec.Label, enabled, approvedPath);
            }
        }
        finally
        {
            root?.Dispose();
        }
    }

    /// <summary>
    /// Server-side guard for the elevated toggle: only the StartupApproved\Run / Run32
    /// keys this service enumerates are writable, and only for a value name that really
    /// exists in the matching Run key. Anything else is refused - the agent must never
    /// become a generic "write any HKLM value" primitive.
    /// </summary>
    public static bool IsAllowedToggleTarget(string approvedPath, string valueName, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(valueName) || valueName.Length > 260 || valueName.Contains('\\'))
        {
            reason = "invalid value name";
            return false;
        }
        if (string.Equals(approvedPath, $@"HKCU:\{ApprovedFolderSubKey}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(approvedPath, $@"HKLM:\{ApprovedFolderSubKey}", StringComparison.OrdinalIgnoreCase))
        {
            var folder = StartupFolder(approvedPath.StartsWith("HKLM:", StringComparison.OrdinalIgnoreCase));
            if (folder is not null && valueName is not ("." or "..")
                && valueName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                && !valueName.EndsWith('.') && !valueName.EndsWith(' ')
                && IsStartupFile(Path.Combine(folder, valueName))) return true;
            reason = Loc.Tr("Запись в папке автозагрузки недоступна или больше не существует.");
            return false;
        }
        RegistryKey root;
        string runKey;
        if (string.Equals(approvedPath, $@"HKCU:\{ApprovedSubKey}", StringComparison.OrdinalIgnoreCase))
        {
            root = Platform.UserContext.OpenUserRoot(writable: false); // item 19: read-only check
            runKey = RunSubKey;
        }
        else if (string.Equals(approvedPath, $@"HKLM:\{ApprovedSubKey}", StringComparison.OrdinalIgnoreCase))
        {
            root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            runKey = RunSubKey;
        }
        else if (string.Equals(approvedPath, $@"HKCU:\{ApprovedSubKey32}", StringComparison.OrdinalIgnoreCase))
        {
            // audit S3: a 32-bit user entry lives in HKCU\...\Wow6432Node\...\Run
            // and its approval in HKCU\...\StartupApproved\Run32
            root = Platform.UserContext.OpenUserRoot(writable: false);
            runKey = RunSubKeyWow64;
        }
        else if (string.Equals(approvedPath, $@"HKLM:\{ApprovedSubKey32}", StringComparison.OrdinalIgnoreCase))
        {
            root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            runKey = RunSubKeyWow64;
        }
        else
        {
            reason = "path is not a StartupApproved\\Run key";
            return false;
        }

        using var _ = root;
        using var run = root.OpenSubKey(runKey);
        if (run?.GetValue(valueName) is null)
        {
            reason = "no such autostart entry in the Run key";
            return false;
        }
        return true;
    }

    /// <summary>StartupApproved payload: 02 = enabled, 03 + timestamp = disabled.</summary>
    public static string ApprovedValueBase64(bool enable)
    {
        var data = new byte[12];
        data[0] = enable ? (byte)0x02 : (byte)0x03;
        if (!enable)
        {
            var ft = DateTime.Now.ToFileTimeUtc();
            BitConverter.GetBytes(ft).CopyTo(data, 4);
        }
        return Convert.ToBase64String(data);
    }
}
