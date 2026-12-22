using System.Globalization;
using Microsoft.Win32;
using Wc.Core.Platform;
using Wc.Core.Primitives;
using Wc.Core.Startup;

namespace Wc.Core.Applications;

public enum AppCheck { Unknown, Present, Changed, Missing }
public enum TraceCheck { NotApplicable, Unknown, NotFound, Exists }
public sealed record AppReview(AppCheck Registration, TraceCheck Folder = TraceCheck.NotApplicable,
    string? FolderPath = null, TraceCheck RegistrationKey = TraceCheck.NotApplicable);

/// <summary>No delete API. Only the exact registration and an associated directory,
/// never a recursive search or a guess based on the publisher or application name.</summary>
public static class AppFiles
{
    internal static AppImage? ParseIcon(string? raw, bool package = false)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 300 || raw.Any(char.IsControl)) return null;
        string path = raw.Trim();
        int index = 0;
        if (!package && path.LastIndexOf(',') is int split && split > 0 &&
            int.TryParse(path.AsSpan(split + 1).Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
        {
            if (n is < -65535 or > 65535) return null;
            index = n;
            path = path[..split].Trim();
        }
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
        if (!LocalIconFile.IsPlainPath(path) || path.Contains('%')) return null;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return (package ? ext == ".png" : ext is ".ico" or ".exe" or ".dll") ? new(path, index) : null;
    }

    private static string[] ProgramRoots() => [
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolderOption.DoNotVerify),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolderOption.DoNotVerify)
    ];

    internal static bool BelowProgramRoot(string path, IEnumerable<string> roots) =>
        LocalIconFile.IsPlainPath(path) && roots.Any(root => !string.IsNullOrEmpty(root)
            && LocalIconFile.IsPlainPath(root) && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase));

    private static bool PlainDirectory(string path) => StartupInventory.AllowedFolder(path,
        drive => new DriveInfo(drive).DriveType == DriveType.Fixed, File.GetAttributes);

    // Keep this read-only handle alive while extracting icons. No remote/placeholder
    // content, junctions, file associations, shell extension handlers or process launch.
    public static Stream? OpenImage(AppImage image)
    {
        string file = image.File;
        if (!BelowProgramRoot(file, ProgramRoots()) || !PlainDirectory(Path.GetDirectoryName(file)!) ||
            Path.GetExtension(file).ToLowerInvariant() is not (".png" or ".ico" or ".exe" or ".dll"))
            return null;
        return SafeFileOps.OpenLocalRead(file);
    }

    internal static AppCheck Reconcile(AppRecord before, string sid, AppSnapshot after)
    {
        if (string.IsNullOrWhiteSpace(sid) || after.Sid != sid) return AppCheck.Unknown;
        var rows = after.Items.Where(a => a.Origin == before.Origin && (a.Id.Equals(before.Id, StringComparison.OrdinalIgnoreCase)
            || !before.Desktop && a.Package.Equals(before.Package, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (rows.Length != 0)
            return rows.Length == 1 && rows[0].Id.Equals(before.Id, StringComparison.OrdinalIgnoreCase)
                && before.Title == rows[0].Title && before.Version == rows[0].Version && before.Publisher == rows[0].Publisher
                ? AppCheck.Present : AppCheck.Changed;
        return after.Incomplete.Contains(before.Origin) ? AppCheck.Unknown : AppCheck.Missing;
    }

    internal static string? Folder(AppRecord app, string localAppData, string[] programRoots)
    {
        if (!app.Desktop)
        {
            if (app.Family.Length is < 4 or > 100 || !app.Family.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
                || !app.Family.StartsWith(app.Package + "_", StringComparison.OrdinalIgnoreCase) ||
                !LocalIconFile.IsPlainPath(localAppData)) return null;
            string path = Path.Combine(localAppData, "Packages", app.Family);
            return LocalIconFile.IsPlainPath(path) ? path : null;
        }
        return app.Location is { } folder && BelowProgramRoot(folder, programRoots) ? folder : null;
    }

    private static TraceCheck CheckKey(AppRecord app)
    {
        if (!app.Desktop) return TraceCheck.NotApplicable;
        try
        {
            var hive = app.Origin == AppOrigin.User ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
            var view = app.Origin == AppOrigin.Machine32 ? RegistryView.Registry32 : RegistryView.Registry64;
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", writable: false);
            return key == null ? TraceCheck.Unknown :
                key.GetSubKeyNames().Contains(app.Id, StringComparer.OrdinalIgnoreCase) ? TraceCheck.Exists : TraceCheck.NotFound;
        }
        catch (Exception e) when (AppInventory.Recoverable(e)) { return TraceCheck.Unknown; }
    }

    public static AppReview Review(AppRecord before, string sid, AppSnapshot after)
    {
        if (UserContext.IsRedirected || NativeProcess.IsElevated() || sid != UserContext.CurrentProcessSid())
            return new(AppCheck.Unknown);
        var state = Reconcile(before, sid, after);
        if (state != AppCheck.Missing) return new(state);
        string? directory = Folder(before, UserContext.LocalAppData, ProgramRoots());
        var key = CheckKey(before);
        if (directory is null) return new(state, RegistrationKey: key);
        try
        {
            return PlainDirectory(directory) ? new(state, TraceCheck.Exists, directory, key)
                : new(state, TraceCheck.Unknown, RegistrationKey: key);
        }
        catch (Exception e) when (e is DirectoryNotFoundException or FileNotFoundException)
        { return new(state, TraceCheck.NotFound, RegistrationKey: key); }
        catch (Exception e) when (AppInventory.Recoverable(e))
        { return new(state, TraceCheck.Unknown, RegistrationKey: key); }
    }
}
