using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Wc.Core.Primitives;

namespace Wc.Core.Safety;

/// <summary>Contract for the H-3 backup gate; injectable for tests.</summary>
public interface IRegistryBackupProvider
{
    RegistryBackupService.BackupOutcome Export(IEnumerable<string> catalogPaths, string sessionName);
}

/// <summary>
/// Targeted .reg backups of exactly the keys about to change (Kudu rule), exported via
/// reg.exe into a timestamped folder; only the newest <see cref="KeepSessions"/> backup
/// runs are kept. Port of WinControl 2.x Core.ps1 Export-WcRegistryBackup.
/// </summary>
public sealed class RegistryBackupService : IRegistryBackupProvider
{
    // item 23: aligned with the journal (RevertJournal.MaxSessions = 30) - BackupFolder
    // references from old reports must not point into deleted folders while the journal
    // session still exists
    public const int KeepSessions = 30;

    /// <summary>H-3 honesty: "nothing existed to back up" (a batch that only CREATES new
    /// keys) is not a failure, but "keys existed and none could be exported" is.</summary>
    public sealed record BackupOutcome(string? Folder, int ExistingKeys, int Exported, int UnknownKeys = 0)
    {
        public bool Complete => UnknownKeys == 0 && ExistingKeys >= 0 && Exported == ExistingKeys
            && (Exported == 0 || !string.IsNullOrWhiteSpace(Folder));
    }

    internal enum KeyPresence { Missing, Exists, Unknown }
    private readonly Func<string, KeyPresence> _probe;
    private readonly Func<string, string, bool> _export;


    private readonly string _backupsRoot;
    public RegistryBackupService(string? backupsRoot = null)
        : this(backupsRoot, ProbeKey, ExportKey) { }

    internal RegistryBackupService(string? backupsRoot, Func<string, KeyPresence> probe, Func<string, string, bool> export)
    {
        _backupsRoot = backupsRoot ?? WcPaths.BackupsDir();
        _probe = probe;
        _export = export;
    }

    // A 32-bit helper on a 64-bit OS must export the same native view as ProbeKey.
    private static string RegExe => Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Sysnative", "reg.exe")
        : Path.Combine(Environment.SystemDirectory, "reg.exe");

    /// <summary>Exports each existing key. <see cref="BackupOutcome.ExistingKeys"/> counts the
    /// keys that exist on the machine, <see cref="BackupOutcome.Exported"/> how many of them
    /// produced a .reg file; the folder is null when nothing was exported.</summary>
    public BackupOutcome Export(IEnumerable<string> catalogPaths, string sessionName)
    {
        Platform.SafeFileOps.EnsureSafeDirectory(_backupsRoot);
        var folder = Path.Combine(_backupsRoot, BuildFolderName(DateTime.Now, sessionName, Directory.EnumerateDirectories(_backupsRoot)));
        Platform.SafeFileOps.EnsureSafeDirectory(folder);

        var exported = 0;
        var existing = 0;
        var unknown = 0;
        foreach (var catalogPath in catalogPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var state = _probe(catalogPath);
            if (state == KeyPresence.Missing) continue;
            if (state != KeyPresence.Exists) { unknown++; continue; }

            existing++;
            var regForm = RegistryPath.ToRegExeForm(catalogPath);
            var file = Path.Combine(folder, $"key_{existing:D2}_{SafeFileName(regForm)}.reg");
            if (_export(regForm, file) && File.Exists(file) && new FileInfo(file).Length > 0) exported++;
        }

        if (exported == 0)
        {
            try { Directory.Delete(folder, recursive: true); } catch { /* best effort */ }
            return new BackupOutcome(null, existing, 0, unknown);
        }
        var outcome = new BackupOutcome(folder, existing, exported, unknown);
        if (outcome.Complete) Prune(); // an unsuccessful backup must not evict a good one
        return outcome;
    }

    // reg.exe query uses the same general failure status for a missing key and access
    // denied. Ask the registry for the actual status rather than guessing from localized
    // stderr. Match RegistryService's 64-bit view and target-user hive.
    internal static KeyPresence ClassifyOpenStatus(int status) => status switch
    {
        0 => KeyPresence.Exists,
        2 or 3 => KeyPresence.Missing, // ERROR_FILE_NOT_FOUND / ERROR_PATH_NOT_FOUND
        _ => KeyPresence.Unknown,
    };

    private static KeyPresence ProbeKey(string catalogPath)
    {
        var (hive, subkey) = RegistryPath.Parse(catalogPath);
        // The hive pseudo-handle is a sign-extended 32-bit integer on Win64.
        const int keyRead64 = 0x20019 | 0x0100;
        var status = RegOpenKeyExW((nint)(int)hive, subkey, 0, keyRead64, out var handle);
        using (handle) return ClassifyOpenStatus(status);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyExW(nint key, string subKey, int options, int desiredAccess,
        out SafeRegistryHandle result);

    private static bool ExportKey(string regForm, string file) =>
        Platform.ProcessProbe.RunWithExit(RegExe, ["export", regForm, file, "/y"], 20_000)
            is { ExitCode: 0 };

    private void Prune()
    {
        var dirs = Directory.EnumerateDirectories(_backupsRoot)
            .Where(d => !Platform.SafeFileOps.IsReparsePoint(d))
            .Select(d => (Path: d, Time: Directory.GetLastWriteTimeUtc(d)))
            .OrderByDescending(x => x.Time)
            .ToList();
        foreach (var d in dirs.Skip(KeepSessions))
        {
            if (Platform.SafeFileOps.IsReparsePoint(d.Path)) continue;
            try { Directory.Delete(d.Path, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>Item 23: two packages applied within the same second must not merge into
    /// one folder - a counter suffix disambiguates second-level collisions.</summary>
    internal static string BuildFolderName(DateTime stamp, string sessionName, IEnumerable<string> existing)
    {
        var baseName = $"{stamp:yyyyMMdd_HHmmss}_{Sanitize(sessionName)}";
        var taken = new HashSet<string>(existing.Select(d => Path.GetFileName(d)),
            StringComparer.OrdinalIgnoreCase);
        var name = baseName;
        var i = 2;
        while (taken.Contains(name))
        {
            name = $"{baseName}_{i}";
            i++;
        }
        return name;
    }

    private static string Sanitize(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        return sb.ToString();
    }

    private static string SafeFileName(string regForm)
    {
        var sb = new System.Text.StringBuilder(regForm.Length);
        foreach (var c in regForm)
            sb.Append(char.IsLetterOrDigit(c) ? c : '-');
        return sb.ToString()[..Math.Min(sb.Length, 60)];
    }
}
