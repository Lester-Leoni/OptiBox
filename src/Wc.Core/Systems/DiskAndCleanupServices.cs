using Windows.Management.Deployment;
using Wc.Core.Catalog;
using Wc.Core.Clean;
using Wc.Core.Platform;

namespace Wc.Core.Systems;

public sealed record FolderUsage(string Path, string Name, long Bytes, int Files);

public sealed record DiskCleanupTarget(string Id, string Title, string Path, long Bytes, int Files, string Hint);

public sealed record DiskUsageSnapshot(string Root, long TotalBytes, long FreeBytes,
    IReadOnlyList<FolderUsage> TopFolders, IReadOnlyList<DiskCleanupTarget> Targets);

/// <summary>Read-only disk usage overview for the Windows Center: top-level folder sizes and
/// well-known cleanup targets. Never deletes, never follows reparse points, never recalls cloud files.</summary>
public static class DiskUsageService
{
    private const int MaxEntriesPerFolder = 250_000;

    public static DiskUsageSnapshot Read(string root, int top = 12, CancellationToken ct = default)
    {
        var full = Path.GetFullPath(root);
        var driveRoot = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(driveRoot)) throw new IOException("no volume root");
        var drive = new DriveInfo(driveRoot);
        if (!drive.IsReady) throw new IOException("volume is not ready");

        var folders = new List<FolderUsage>();
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes,
                ReturnSpecialDirectories = false,
            };
            foreach (var dir in new DirectoryInfo(full).EnumerateDirectories("*", options))
            {
                ct.ThrowIfCancellationRequested();
                var (bytes, files) = Measure(dir.FullName, ct);
                folders.Add(new FolderUsage(dir.FullName, dir.Name, bytes, files));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* partial snapshot */ }

        var targets = new List<DiskCleanupTarget>();
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? driveRoot;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        AddTarget(targets, "windows-old", "Предыдущая установка Windows (Windows.old)",
            Path.Combine(systemDrive, "Windows.old"), "Удаляется только через параметры Windows / очистку диска", ct);
        AddTarget(targets, "driver-store", "Хранилище драйверов (DriverStore)",
            Path.Combine(Environment.SystemDirectory, "DriverStore", "FileRepository"), "Очистка старых пакетов — в разделе «Драйверы»", ct);
        AddTarget(targets, "wu-cache", "Кэш Центра обновлений",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SoftwareDistribution", "Download"), "Можно очистить в «Очистке»", ct);
        AddTarget(targets, "thumb-cache", "Кэш эскизов Проводника",
            Path.Combine(local, "Microsoft", "Windows", "Explorer"), "Кэш thumbcache_*.db; закрывается Проводником", ct);

        return new DiskUsageSnapshot(full, drive.TotalSize, drive.TotalFreeSpace,
            folders.OrderByDescending(f => f.Bytes).Take(Math.Max(1, top)).ToArray(),
            targets);
    }

    private static void AddTarget(List<DiskCleanupTarget> targets, string id, string title, string path, string hint, CancellationToken ct)
    {
        if (!Directory.Exists(path)) return;
        var (bytes, files) = Measure(path, ct);
        targets.Add(new DiskCleanupTarget(id, title, path, bytes, files, hint));
    }

    public static (long Bytes, int Files) Measure(string directory, CancellationToken ct = default)
    {
        long bytes = 0;
        var files = 0;
        var pending = new Stack<string>();
        pending.Push(directory);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes,
            ReturnSpecialDirectories = false,
        };
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = pending.Pop();
            try
            {
                if (SafeFileOps.IsReparsePoint(current)) continue;
                foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos("*", options))
                {
                    if ((entry.Attributes & (FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes)) != 0) continue;
                    if (entry is DirectoryInfo sub) { pending.Push(sub.FullName); continue; }
                    if (entry is FileInfo file)
                    {
                        bytes += file.Length;
                        if (++files >= MaxEntriesPerFolder) return (bytes, files);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* skip unreadable subtree */ }
        }
        return (bytes, files);
    }
}

public sealed record LeftoverFolder(string Path, string Name, long Bytes, int Files);

/// <summary>Read-only detection of AppX package data folders that no longer belong to any
/// package registered for the current user (typical uninstall leftovers). Never deletes.</summary>
public static class LeftoverService
{
    public static IReadOnlyList<LeftoverFolder> FindOrphanedPackageFolders()
    {
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        if (!Directory.Exists(packages) || SafeFileOps.IsReparsePoint(packages)) return [];
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var manager = new PackageManager();
            foreach (var pkg in manager.FindPackagesForUser(""))
            {
                try { if (pkg.Id?.FamilyName is { Length: > 0 } family) installed.Add(family); }
                catch { /* skip broken package */ }
            }
        }
        catch { return []; }
        var result = new List<LeftoverFolder>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(packages))
            {
                if (SafeFileOps.IsReparsePoint(dir)) continue;
                var name = Path.GetFileName(dir);
                if (installed.Contains(name)) continue;
                var (bytes, files) = DiskUsageService.Measure(dir);
                result.Add(new LeftoverFolder(dir, name, bytes, files));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result.OrderByDescending(x => x.Bytes).Take(100).ToArray();
    }
}

public sealed record DuplicateRecycleOutcome(string Path, DeleteOutcome Outcome, long Bytes);

/// <summary>Safe duplicate cleanup: only the explicit "move to Recycle Bin" route, with the
/// same identity/reparse/hardlink verification as cleaning. No permanent deletion here.</summary>
public static class DuplicateCleaner
{
    public static IReadOnlyList<DuplicateRecycleOutcome> Recycle(IReadOnlyList<string> paths, nint owner,
        Func<bool>? cancelled = null)
    {
        var results = new List<DuplicateRecycleOutcome>();
        var items = new List<CleanItem>();
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!DeletionPathPolicy.IsAllowedFile(path, out _))
            {
                results.Add(new(path, DeleteOutcome.Unsafe, 0));
                continue;
            }
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) { results.Add(new(path, DeleteOutcome.NotFound, 0)); continue; }
                var identity = SafeDeleter.CaptureIdentity(path, info.Length, info.LastWriteTimeUtc);
                if (identity is null) { results.Add(new(path, DeleteOutcome.Unsafe, 0)); continue; }
                items.Add(new CleanItem(CleanEngine.ItemId(path), "duplicates", Loc.Tr("Дубликаты"), path,
                    info.Length, info.LastWriteTimeUtc) { Identity = identity });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                results.Add(new(path, DeleteOutcome.Failed, 0));
            }
        }
        if (items.Count == 0) return results;
        var receipts = WindowsRecycler.Recycle(items, owner, cancelled);
        foreach (var item in items)
        {
            var outcome = receipts.TryGetValue(item.Path, out var value) ? value : DeleteOutcome.Failed;
            results.Add(new(item.Path, outcome, outcome == DeleteOutcome.DeletedRecycled ? item.Bytes : 0));
        }
        return results;
    }
}

/// <summary>User-selected folder cleaning (non-elevated, Recycle Bin only). The folder must pass
/// DeletionPathPolicy; the rule scans files older than one day and never follows reparse points.</summary>
public static class CustomFolderCleanService
{
    public const string RuleId = "clean.custom.folder";

    public static CleanRule BuildRule(string folder) => new()
    {
        Id = RuleId,
        Category = "cleaning",
        Group = Loc.Tr("Выбранная папка"),
        Title = Loc.Tr("Пользовательская папка"),
        Risk = "low",
        DefaultSelected = false,
        RequiresAdmin = false,
        Verification = new CatalogVerification { Evidence = "user-selected folder", VerifiedAt = "2026-12-27", References = [] },
        Paths = [new CleanPath { Path = folder, MinAgeDays = 1 }],
    };

    public static bool IsAllowedFolder(string folder, out string reason)
    {
        var full = Path.GetFullPath(folder);
        if (!DeletionPathPolicy.IsAllowed(full, out reason)) return false;
        if (SafeFileOps.IsReparsePoint(full)) { reason = "reparse point"; return false; }
        if (!Directory.Exists(full)) { reason = "folder does not exist"; return false; }
        return true;
    }
}
