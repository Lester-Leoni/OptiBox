using Windows.Management.Deployment;
using Wc.Core.Catalog;
using Wc.Core.Clean;
using Wc.Core.Platform;
using Wc.Core.Status;

namespace Wc.Core.Systems;

public sealed record FolderUsage(string Path, string Name, long Bytes, int Files);

public sealed record DiskMapNode(string Path, string Name, long Bytes, int Files,
    bool Truncated, IReadOnlyList<DiskMapNode> Children, bool IsSyntheticAggregate = false);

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

    public static (long Bytes, int Files) Measure(string directory, CancellationToken ct = default) =>
        MeasureTracked(directory, ct, out _);

    private static (long Bytes, int Files) MeasureTracked(string directory, CancellationToken ct, out bool truncated)
    {
        long bytes = 0;
        var files = 0;
        truncated = false;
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
                        if (++files >= MaxEntriesPerFolder) { truncated = true; return (bytes, files); }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* skip unreadable subtree */ }
        }
        return (bytes, files);
    }

    /// <summary>Plan v3 S9: level-1 + level-2 hierarchy under root for the treemap. Small folders
    /// omitted beyond top-K are grouped into a synthetic "Остальные папки" node (IsSyntheticAggregate
    /// = true, empty Path — never opens Explorer and never offers cleanup).</summary>
    public static IReadOnlyList<DiskMapNode> ReadTree(string root, int topLevel1 = 20,
        int topChildrenPerFolder = 12, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested(); // deterministic pre-cancellation before any IO
        var full = Path.GetFullPath(root);
        if (!Directory.Exists(full) || SafeFileOps.IsReparsePoint(full)) return [];

        var level1 = EnumerateChildDirs(full, ct).ToList();
        var nodes = new List<DiskMapNode>();
        var deferred = new List<(string Path, string Name, long Bytes, int Files, bool Trunc)>();
        foreach (var (path, name) in level1)
        {
            ct.ThrowIfCancellationRequested();
            var (bytes, files) = MeasureTracked(path, ct, out var trunc);
            deferred.Add((path, name, bytes, files, trunc));
        }

        var ordered = deferred.OrderByDescending(x => x.Bytes).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var item in ordered.Take(Math.Max(1, topLevel1)))
        {
            ct.ThrowIfCancellationRequested();
            var children = ChildrenFor(item.Path, topChildrenPerFolder, ct);
            nodes.Add(new DiskMapNode(item.Path, item.Name, item.Bytes, item.Files, item.Trunc, children));
        }

        var omitted = ordered.Skip(Math.Max(1, topLevel1)).ToArray();
        if (omitted.Length > 0)
        {
            nodes.Add(new DiskMapNode("", Loc.Tr($"Остальные папки ({omitted.Length})"),
                omitted.Sum(x => x.Bytes), omitted.Sum(x => x.Files), omitted.Any(x => x.Trunc), [], IsSyntheticAggregate: true));
        }
        return nodes;
    }

    private static IReadOnlyList<DiskMapNode> ChildrenFor(string parentPath, int topChildrenPerFolder, CancellationToken ct)
    {
        var kids = new List<(string Path, string Name, long Bytes, int Files, bool Trunc)>();
        foreach (var (path, name) in EnumerateChildDirs(parentPath, ct))
        {
            ct.ThrowIfCancellationRequested();
            var (bytes, files) = MeasureTracked(path, ct, out var tr);
            kids.Add((path, name, bytes, files, tr));
        }
        var ordered = kids.OrderByDescending(k => k.Bytes).ThenBy(k => k.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var result = new List<DiskMapNode>();
        foreach (var k in ordered.Take(Math.Max(1, topChildrenPerFolder)))
            result.Add(new DiskMapNode(k.Path, k.Name, k.Bytes, k.Files, k.Trunc, []));
        var rest = ordered.Skip(Math.Max(1, topChildrenPerFolder)).ToArray();
        if (rest.Length > 0)
            result.Add(new DiskMapNode("", Loc.Tr($"Остальные папки ({rest.Length})"),
                rest.Sum(x => x.Bytes), rest.Sum(x => x.Files), rest.Any(x => x.Trunc), [], IsSyntheticAggregate: true));
        return result;
    }

    private static IEnumerable<(string Path, string Name)> EnumerateChildDirs(string root, CancellationToken ct)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes,
            ReturnSpecialDirectories = false,
        };
        var list = new List<(string Path, string Name)>();
        try
        {
            foreach (var entry in new DirectoryInfo(root).EnumerateDirectories("*", options))
            {
                ct.ThrowIfCancellationRequested();
                if ((entry.Attributes & (FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes)) != 0) continue;
                list.Add((entry.FullName, entry.Name));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return list;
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

    public static string GetPackagesRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");

    private static HashSet<string>? TryReadInstalledFamilyNames()
    {
        try
        {
            var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var manager = new PackageManager();
            foreach (var pkg in manager.FindPackagesForUser(""))
            {
                try { if (pkg.Id?.FamilyName is { Length: > 0 } family) installed.Add(family); }
                catch { /* skip broken package */ }
            }
            return installed;
        }
        catch { return null; }
    }

    /// <summary>Pure structural guard (no filesystem access): folderPath canonicalizes to a
    /// DIRECT child of packagesRoot (exact parent equality, never a subfolder or the root itself),
    /// with a clean family-name leaf and a passing DeletionPathPolicy. Raw '.'/'..' segments,
    /// UNC and device-namespace paths are rejected before canonicalization.</summary>
    public static bool IsDirectChildOfPackages(string? folderPath, string? packagesRoot, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(packagesRoot))
        { reason = Loc.Tr("путь пуст"); return false; }

        var rawFolder = folderPath.Replace('/', '\\');
        var rawRoot = packagesRoot.Replace('/', '\\');
        if (rawFolder.StartsWith(@"\\", StringComparison.Ordinal) || rawRoot.StartsWith(@"\\", StringComparison.Ordinal))
        { reason = Loc.Tr("UNC/сетевой путь"); return false; }
        if (rawFolder.Split('\\').Any(s => s is ".." or ".") || rawRoot.Split('\\').Any(s => s is ".." or "."))
        { reason = Loc.Tr("относительный сегмент ('.' или '..')"); return false; }
        if (!Path.IsPathFullyQualified(folderPath) || !Path.IsPathFullyQualified(packagesRoot))
        { reason = Loc.Tr("не абсолютный путь"); return false; }

        string fullFolder, fullRoot;
        try
        {
            fullFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
            fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packagesRoot));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            reason = Loc.Tr("некорректный путь");
            return false;
        }

        var parent = Path.GetDirectoryName(fullFolder);
        if (string.IsNullOrEmpty(parent) || !string.Equals(parent, fullRoot, StringComparison.OrdinalIgnoreCase))
        { reason = Loc.Tr("путь не является непосредственной подпапкой Packages"); return false; }

        var leaf = Path.GetFileName(fullFolder);
        if (leaf.Length is 0 or > 200 || leaf is "." or ".." || leaf.Contains("..", StringComparison.Ordinal)
            || leaf.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0)
        { reason = Loc.Tr("недопустимое имя папки пакета"); return false; }

        if (!DeletionPathPolicy.IsAllowed(fullFolder, out var policyReason))
        { reason = policyReason; return false; }
        return true;
    }

    public static bool TryVerifyStillOrphaned(string folderPath, out string reason) =>
        TryVerifyStillOrphaned(folderPath, GetPackagesRoot(), Directory.Exists, SafeFileOps.IsReparsePoint,
            TryReadInstalledFamilyNames(), out reason);

    internal static bool TryVerifyStillOrphaned(string? folderPath, string packagesRoot,
        Func<string, bool> directoryExists, Func<string, bool> isReparsePoint,
        IEnumerable<string>? liveFamilyNames, out string reason)
    {
        if (!IsDirectChildOfPackages(folderPath, packagesRoot, out reason)) return false;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath!));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packagesRoot));

        bool exists, rootReparse, dirReparse;
        try
        {
            exists = directoryExists(full);
            rootReparse = isReparsePoint(root);
            dirReparse = isReparsePoint(full);
        }
        catch { reason = Loc.Tr("ошибка проверки каталога"); return false; }

        if (!exists) { reason = Loc.Tr("папка не существует или является файлом"); return false; }
        if (rootReparse || dirReparse) { reason = Loc.Tr("папка или Packages является точкой соединения (reparse point)"); return false; }
        if (liveFamilyNames is null) { reason = Loc.Tr("не удалось проверить список установленных пакетов"); return false; }

        var name = Path.GetFileName(full);
        foreach (var family in liveFamilyNames)
            if (string.Equals(family, name, StringComparison.OrdinalIgnoreCase))
            { reason = Loc.Tr("пакет снова зарегистрирован у пользователя — очистка запрещена"); return false; }

        reason = "";
        return true;
    }

    public static (IReadOnlyList<string> Verified, IReadOnlyList<string> Rejected) FilterStillOrphaned(
        IEnumerable<string>? candidates) =>
        FilterStillOrphaned(candidates, GetPackagesRoot(), Directory.Exists, SafeFileOps.IsReparsePoint,
            TryReadInstalledFamilyNames());

    internal static (IReadOnlyList<string> Verified, IReadOnlyList<string> Rejected) FilterStillOrphaned(
        IEnumerable<string>? candidates, string packagesRoot, Func<string, bool> directoryExists,
        Func<string, bool> isReparsePoint, IEnumerable<string>? liveFamilyNames)
    {
        var verified = new List<string>();
        var rejected = new List<string>();
        foreach (var p in candidates ?? [])
        {
            if (TryVerifyStillOrphaned(p, packagesRoot, directoryExists, isReparsePoint, liveFamilyNames, out var reason))
                verified.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)));
            else
                rejected.Add(p + " — " + reason);
        }
        return (verified, rejected);
    }

    /// <summary>Builds synthetic rules for the DIRECT in-process CleanEngine (never broker/SanitizeRules:
    /// SanitizeRules is only for ${variable} templates with user.clean.* ids and MinAgeDays >= 1).
    /// Each folder gets its own RuleId (user.leftover.appx.N) so grouping never merges distinct folders.</summary>
    public static IReadOnlyList<CleanRule> BuildLeftoverRules(IEnumerable<string>? verifiedPaths) =>
        BuildLeftoverRules(verifiedPaths, GetPackagesRoot());

    internal static IReadOnlyList<CleanRule> BuildLeftoverRules(IEnumerable<string>? verifiedPaths, string packagesRoot)
    {
        var rules = new List<CleanRule>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in verifiedPaths ?? [])
        {
            if (!IsDirectChildOfPackages(p, packagesRoot, out _)) continue;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
            if (!seen.Add(full)) continue;
            var index = rules.Count;
            rules.Add(new CleanRule
            {
                Id = $"user.leftover.appx.{index}",
                Category = "cleaning",
                Group = Loc.Tr("Остатки Store-приложений"),
                Title = Path.GetFileName(full),
                Risk = "low",
                DefaultSelected = false,
                RequiresAdmin = false,
                Verification = new CatalogVerification
                {
                    Evidence = "verified orphaned AppX family folder in current user Packages",
                    VerifiedAt = "2026-12-27",
                    References = [],
                },
                Paths = [new CleanPath { Path = full, MinAgeDays = 0 }],
            });
        }
        return rules;
    }
}

public enum DuplicateKeepStrategy
{
    ShortestPath,
    NewestModified,
    PreferredDirectory,
    FirstEnumerated,
}

public sealed record DuplicateGroupChoice(string GroupId, IReadOnlyList<string> Candidates,
    string KeepPath, bool SelectedByDefault = false, bool PreferredDirectoryFallback = false)
{
    public IReadOnlyList<string> Extras => Candidates
        .Where(c => !string.Equals(c, KeepPath, StringComparison.OrdinalIgnoreCase))
        .ToArray();
}

/// <summary>Plan v3 S3: pure keep-file chooser for duplicate groups. Never chooses what to delete
/// on its own: SelectedByDefault is always false and KeepPath is always one of Candidates.</summary>
public static class DuplicateSelectionPlanner
{
    public static IReadOnlyList<DuplicateGroupChoice> Build(IReadOnlyList<DuplicateGroup>? groups,
        DuplicateKeepStrategy strategy, string? preferredDirectory = null)
    {
        if (groups is null || groups.Count == 0) return [];
        var result = new List<DuplicateGroupChoice>();
        for (var i = 0; i < groups.Count; i++)
        {
            var candidates = (groups[i]?.Paths ?? [])
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (candidates.Length == 0) continue;
            var keep = ChooseKeep(candidates, strategy, preferredDirectory, out var fallback);
            result.Add(new DuplicateGroupChoice($"{groups[i].Sha256Hex}:{i}", candidates, keep, false, fallback));
        }
        return result;
    }

    public static string ChooseKeep(IReadOnlyList<string> candidates, DuplicateKeepStrategy strategy,
        string? preferredDirectory = null) =>
        ChooseKeep(candidates, strategy, preferredDirectory, out _);

    public static string ChooseKeep(IReadOnlyList<string> candidates, DuplicateKeepStrategy strategy,
        string? preferredDirectory, out bool preferredFallback)
    {
        preferredFallback = false;
        if (candidates is null || candidates.Count == 0) return "";
        var list = candidates.Where(c => !string.IsNullOrWhiteSpace(c)).ToArray();
        if (list.Length == 0) return "";

        string Shortest(IEnumerable<string> pool) => pool
            .OrderBy(c => c.Length)
            .ThenBy(c => c, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c, StringComparer.Ordinal)
            .First();

        switch (strategy)
        {
            case DuplicateKeepStrategy.FirstEnumerated:
                return list[0];
            case DuplicateKeepStrategy.NewestModified:
                return list
                    .OrderByDescending(SafeLastWriteUtc)
                    .ThenBy(c => c.Length)
                    .ThenBy(c => c, StringComparer.OrdinalIgnoreCase)
                    .First();
            case DuplicateKeepStrategy.PreferredDirectory:
                if (TryGetPreferredPrefix(preferredDirectory, out var prefix))
                {
                    var matches = list.Where(c => SafeFullPathStartsWith(c, prefix)).ToArray();
                    if (matches.Length > 0) return Shortest(matches);
                }
                preferredFallback = true;
                return Shortest(list);
            default:
                return Shortest(list);
        }
    }

    private static DateTime SafeLastWriteUtc(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }

    private static bool SafeFullPathStartsWith(string candidate, string prefix)
    {
        try
        {
            var full = Path.GetFullPath(candidate);
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    internal static bool TryGetPreferredPrefix(string? preferredDirectory, out string prefix)
    {
        prefix = "";
        if (string.IsNullOrWhiteSpace(preferredDirectory)) return false;
        var raw = preferredDirectory.Replace('/', '\\');
        if (raw.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        if (raw.Split('\\').Any(s => s is ".." or ".")) return false;
        if (!Path.IsPathFullyQualified(preferredDirectory)) return false;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(preferredDirectory));
            if (!Directory.Exists(full) || SafeFileOps.IsReparsePoint(full)) return false;
            prefix = full.EndsWith('\\') ? full : full + "\\";
            return true;
        }
        catch { return false; }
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
