using System.Diagnostics;
using System.Security;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Wc.Core.Catalog;
using Wc.Core.Clean;
using Wc.Core.Platform;
using Wc.Core.Status;
using Wc.Core.Systems;

namespace Wc.Core.Applications;

public sealed record SnapshotRootInfo(string RootId, string Path, string Kind, string[] NoiseRelativePaths);

public sealed record SnapshotFileEntry(string RootId, string RelativePath, long Size, long LastWriteUtcTicks);

public sealed record SnapshotDirInfo(string RootId, string RelativePath);

public sealed record UninstallEntryInfo(string HiveView, string KeyName, string DisplayName,
    string DisplayVersion, string Publisher, string InstallLocation, string UninstallString, int WindowsInstaller);

public sealed record ServiceSnapshotInfo(string Name, string DisplayName, string State, string StartMode);

public sealed record TaskSnapshotInfo(string FullPath, string TaskName, string TaskPath, string State);

public sealed record InstallSnapshot(string SnapshotId, DateTime CreatedUtc, SnapshotRootInfo[] Roots,
    SnapshotFileEntry[] Files, SnapshotDirInfo[] Dirs, UninstallEntryInfo[] UninstallEntries,
    ServiceSnapshotInfo[] Services, TaskSnapshotInfo[] Tasks, int FileCount, bool Truncated);

public sealed record SnapshotFolderCandidate(string RootId, string RelativePath, string FullPath,
    long Bytes, int FileCount, DateTime NewestFileUtc);

public sealed record InstallDiffResult(
    SnapshotFileEntry[] AddedFiles,
    SnapshotFileEntry[] RemovedFiles,
    SnapshotFileEntry[] ChangedFiles,
    SnapshotDirInfo[] AddedDirs,
    SnapshotFolderCandidate[] AddedRootFolders,
    SnapshotFileEntry[] AddedFilesInExistingFolders,
    UninstallEntryInfo[] AddedUninstallEntries,
    UninstallEntryInfo[] RemovedUninstallEntries,
    ServiceSnapshotInfo[] AddedServices,
    TaskSnapshotInfo[] AddedTasks,
    bool IsIncompleteSnapshot);

public sealed record InstallTrackingSession(string TrackingId, string InstallerPath, string InstallerSignature,
    DateTime StartedUtc, DateTime FinishedUtc, bool StoppedEarly, InstallSnapshot Before, InstallSnapshot After)
{
    public InstallDiffResult ComputeDiff() => InstallSnapshotDiff.ComputeDiff(Before, After);
}

public sealed record SnapshotSessionSummary(string TrackingId, DateTime FinishedUtc, string InstallerPath,
    string InstallerSignature, bool StoppedEarly, int AddedFolderCount);

/// <summary>Plan v3 S7: pure diff of two file/registry/service/task snapshots. Candidate folders
/// for cleanup are ONLY brand-new top folders that did not exist in before.Dirs (never individual
/// new files in shared existing folders).</summary>
public static class InstallSnapshotDiff
{
    internal static string FileKey(string rootId, string rel) => rootId + "\n" + rel;

    public static InstallDiffResult ComputeDiff(InstallSnapshot before, InstallSnapshot after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        var beforeFiles = ToDict(before.Files);
        var afterFiles = ToDict(after.Files);
        var addedFiles = new List<SnapshotFileEntry>();
        var removedFiles = new List<SnapshotFileEntry>();
        var changedFiles = new List<SnapshotFileEntry>();

        foreach (var (k, f) in afterFiles)
        {
            if (!beforeFiles.TryGetValue(k, out var b)) addedFiles.Add(f);
            else if (b.Size != f.Size || b.LastWriteUtcTicks != f.LastWriteUtcTicks) changedFiles.Add(f);
        }
        foreach (var (k, b) in beforeFiles)
            if (!afterFiles.ContainsKey(k)) removedFiles.Add(b);

        var beforeDirs = new HashSet<string>((before.Dirs ?? []).Select(d => FileKey(d.RootId, d.RelativePath)), StringComparer.OrdinalIgnoreCase);
        var addedDirs = (after.Dirs ?? [])
            .Where(d => !string.IsNullOrWhiteSpace(d.RelativePath) && beforeDirs.Add(FileKey(d.RootId, d.RelativePath)))
            .ToArray();
        // Note: HashSet.Add deduplicates duplicates within after.Dirs too.

        var addedRelByRoot = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in addedDirs)
        {
            if (!addedRelByRoot.TryGetValue(d.RootId, out var set))
                addedRelByRoot[d.RootId] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(d.RelativePath);
        }

        var rootPaths = (after.Roots ?? []).ToDictionary(r => r.RootId, r => r.Path, StringComparer.OrdinalIgnoreCase);
        var topKeysByRoot = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var topAccum = new List<(string RootId, string Rel, long Bytes, int Count, long NewestTicks)>();
        foreach (var d in addedDirs)
        {
            var rel = TrimRel(d.RelativePath);
            if (rel.Length == 0) continue;
            if (HasAddedAncestor(d.RootId, rel, addedRelByRoot[d.RootId])) continue; // collapsed under parent new folder
            if (!topKeysByRoot.TryGetValue(d.RootId, out var rootMap))
                topKeysByRoot[d.RootId] = rootMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (rootMap.ContainsKey(rel)) continue;
            rootMap[rel] = topAccum.Count;
            topAccum.Add((d.RootId, rel, 0L, 0, 0L));
        }

        // O(F * depth) single pass over afterFiles instead of O(D * F) prefix scans.
        foreach (var f in afterFiles.Values)
        {
            if (!topKeysByRoot.TryGetValue(f.RootId, out var rootMap)) continue;
            var matchIdx = FindContainingTopFolder(rootMap, TrimRel(f.RelativePath));
            if (matchIdx < 0) continue;
            var acc = topAccum[matchIdx];
            topAccum[matchIdx] = (acc.RootId, acc.Rel, acc.Bytes + f.Size, acc.Count + 1,
                f.LastWriteUtcTicks > acc.NewestTicks ? f.LastWriteUtcTicks : acc.NewestTicks);
        }

        var topFolders = topAccum.Select(acc =>
        {
            rootPaths.TryGetValue(acc.RootId, out var rootPath);
            var full = string.IsNullOrEmpty(rootPath) ? acc.Rel : Path.Combine(rootPath, acc.Rel);
            return new SnapshotFolderCandidate(acc.RootId, acc.Rel, full, acc.Bytes, acc.Count,
                acc.NewestTicks > 0 ? new DateTime(acc.NewestTicks, DateTimeKind.Utc) : DateTime.MinValue);
        }).ToList();

        var filesInOldFolders = addedFiles.Where(f =>
            !(topKeysByRoot.TryGetValue(f.RootId, out var rootMap)
                && FindContainingTopFolder(rootMap, TrimRel(f.RelativePath)) >= 0)).ToArray();

        var beforeUn = UninstallMap(before.UninstallEntries);
        var afterUn = UninstallMap(after.UninstallEntries);
        var addedUn = afterUn.Where(kv => !beforeUn.ContainsKey(kv.Key)).Select(kv => kv.Value).ToArray();
        var removedUn = beforeUn.Where(kv => !afterUn.ContainsKey(kv.Key)).Select(kv => kv.Value).ToArray();

        var beforeSvc = new HashSet<string>((before.Services ?? []).Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
        var addedSvc = (after.Services ?? []).Where(s => !string.IsNullOrWhiteSpace(s.Name) && beforeSvc.Add(s.Name)).ToArray();
        var beforeTask = new HashSet<string>((before.Tasks ?? []).Select(t => t.FullPath), StringComparer.OrdinalIgnoreCase);
        var addedTasks = (after.Tasks ?? []).Where(t => !string.IsNullOrWhiteSpace(t.FullPath) && beforeTask.Add(t.FullPath)).ToArray();

        return new InstallDiffResult(
            addedFiles.ToArray(), removedFiles.ToArray(), changedFiles.ToArray(), addedDirs,
            topFolders.OrderByDescending(f => f.Bytes).ToArray(),
            filesInOldFolders,
            addedUn, removedUn, addedSvc, addedTasks,
            before.Truncated || after.Truncated);
    }

    private static int FindContainingTopFolder(Dictionary<string, int> topFolderMap, string fileRel)
    {
        var idx = fileRel.LastIndexOf('\\');
        while (idx > 0)
        {
            var dir = fileRel[..idx];
            if (topFolderMap.TryGetValue(dir, out var found)) return found;
            idx = dir.LastIndexOf('\\');
        }
        return -1;
    }

    private static bool HasAddedAncestor(string rootId, string rel, HashSet<string> addedSet)
    {
        var parts = rel.Split('\\');
        for (var i = 1; i < parts.Length; i++)
        {
            var prefix = string.Join('\\', parts.Take(i));
            if (addedSet.Contains(prefix)) return true;
        }
        return false;
    }

    private static string TrimRel(string? rel) => (rel ?? "").Trim('\\');

    private static Dictionary<string, SnapshotFileEntry> ToDict(IEnumerable<SnapshotFileEntry>? items)
    {
        var d = new Dictionary<string, SnapshotFileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in items ?? [])
        {
            if (f is null) continue;
            d[FileKey(f.RootId, TrimRel(f.RelativePath))] = f;
        }
        return d;
    }

    private static Dictionary<string, UninstallEntryInfo> UninstallMap(IEnumerable<UninstallEntryInfo>? items)
    {
        var d = new Dictionary<string, UninstallEntryInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in items ?? [])
        {
            if (u is null) continue;
            d[u.HiveView + "|" + u.KeyName] = u;
        }
        return d;
    }
}

/// <summary>Read-only capture of fixed snapshot roots. Never follows reparse directories,
/// never recalls cloud placeholders and never reads file contents (only path/size/mtime).</summary>
public static class InstallSnapshotCapture
{
    public const int MaxEntriesPerSnapshot = 400_000;
    public const int MaxDirsPerSnapshot = 200_000;

    public static IReadOnlyList<SnapshotRootInfo> FixedRoots()
    {
        var list = new List<SnapshotRootInfo>();
        void Add(string id, Environment.SpecialFolder folder, string kind, string[]? noise = null)
        {
            var p = Environment.GetFolderPath(folder);
            if (string.IsNullOrWhiteSpace(p) || !Path.IsPathFullyQualified(p)) return;
            if (list.Any(x => string.Equals(x.Path, p, StringComparison.OrdinalIgnoreCase))) return;
            list.Add(new SnapshotRootInfo(id, p, kind, noise ?? []));
        }
        var noise = new[] { "Temp", @"Microsoft\Windows", @"Microsoft\EdgeUpdate" };
        Add("pf64", Environment.SpecialFolder.ProgramFiles, "all");
        Add("pf32", Environment.SpecialFolder.ProgramFilesX86, "all");
        Add("roaming", Environment.SpecialFolder.ApplicationData, "appdata-top", noise);
        Add("local", Environment.SpecialFolder.LocalApplicationData, "appdata-top", noise);
        Add("common-start", Environment.SpecialFolder.CommonPrograms, "shortcuts");
        // Per-user Start Menu (SpecialFolder.Programs) is skipped as a full AppData root because
        // "Microsoft\Windows" is system noise; track ONLY its .lnk files here (never directories),
        // so per-user non-elevated installers still show new shortcuts in diff (Plan v3 S11 prep).
        Add("user-start", Environment.SpecialFolder.Programs, "shortcuts");
        Add("common-desktop", Environment.SpecialFolder.CommonDesktopDirectory, "shortcuts");
        return list;
    }

    public static InstallSnapshot Capture(string? snapshotId = null, Action<string>? progress = null,
        CancellationToken ct = default)
    {
        var roots = FixedRoots().ToArray();
        var files = new List<SnapshotFileEntry>();
        var dirs = new List<SnapshotDirInfo>();
        var truncated = false;

        progress?.Invoke(Loc.Tr("Сканируем папки…"));
        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            ScanRoot(root, files, dirs, ref truncated, ct);
            if (truncated) break;
        }

        progress?.Invoke(Loc.Tr("Читаем реестр установки…"));
        ct.ThrowIfCancellationRequested();
        var uninstall = ReadUninstallEntries();

        progress?.Invoke(Loc.Tr("Читаем службы и задачи…"));
        ct.ThrowIfCancellationRequested();
        var services = ServiceInventoryService.Read()
            .Select(s => new ServiceSnapshotInfo(s.Name, s.DisplayName, s.State, s.StartMode)).ToArray();
        ct.ThrowIfCancellationRequested();
        var tasks = ServiceInventoryService.ReadScheduledTasks()
            .Select(t => new TaskSnapshotInfo(FocusSessionPlanner.FullTaskPath(t.TaskPath, t.TaskName), t.TaskName, t.TaskPath, t.State)).ToArray();

        return new InstallSnapshot(snapshotId ?? Guid.NewGuid().ToString("N"), DateTime.UtcNow, roots,
            files.ToArray(), dirs.ToArray(), uninstall, services, tasks, files.Count, truncated);
    }

    private static void ScanRoot(SnapshotRootInfo root, List<SnapshotFileEntry> files, List<SnapshotDirInfo> dirs,
        ref bool truncated, CancellationToken ct)
    {
        if (!Directory.Exists(root.Path) || SafeFileOps.IsReparsePoint(root.Path)) return;
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Path));
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes,
            ReturnSpecialDirectories = false,
        };

        var stack = new Stack<(string FullPath, string RelPath)>();
        stack.Push((fullRoot, ""));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dirFull, rel) = stack.Pop();
            try
            {
                foreach (var dirEntry in new DirectoryInfo(dirFull).EnumerateFileSystemInfos("*", options))
                {
                    ct.ThrowIfCancellationRequested();
                    if ((dirEntry.Attributes & (FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes)) != 0) continue;
                    var childRel = rel.Length == 0 ? dirEntry.Name : rel + "\\" + dirEntry.Name;
                    var childFull = Path.Combine(dirFull, dirEntry.Name);

                    if (dirEntry is DirectoryInfo sub)
                    {
                        if (IsNoise(childRel, root)) continue;
                        if (root.Kind != "shortcuts")
                        {
                            if (dirs.Count >= MaxDirsPerSnapshot) { truncated = true; return; }
                            dirs.Add(new SnapshotDirInfo(root.RootId, childRel));
                        }
                        stack.Push((childFull, childRel));
                    }
                    else if (dirEntry is FileInfo f)
                    {
                        // AppData roots only scan contents of subdirectories, never loose root files.
                        if (root.Kind == "appdata-top" && rel.Length == 0) continue;
                        if (root.Kind == "shortcuts" && !f.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) continue;
                        if (files.Count >= MaxEntriesPerSnapshot) { truncated = true; return; }
                        files.Add(new SnapshotFileEntry(root.RootId, childRel, f.Length, f.LastWriteTimeUtc.Ticks));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* skip inaccessible subtree */ }
        }
    }

    private static bool IsNoise(string childRel, SnapshotRootInfo root) =>
        root.NoiseRelativePaths.Any(n => childRel.Equals(n, StringComparison.OrdinalIgnoreCase)
            || childRel.StartsWith(n + "\\", StringComparison.OrdinalIgnoreCase));

    private static UninstallEntryInfo[] ReadUninstallEntries()
    {
        var result = new List<UninstallEntryInfo>();
        ReadUninstallHive(RegistryHive.LocalMachine, RegistryView.Registry64, "HKLM64", result);
        if (Environment.Is64BitOperatingSystem)
            ReadUninstallHive(RegistryHive.LocalMachine, RegistryView.Registry32, "HKLM32", result);
        ReadUninstallHive(RegistryHive.CurrentUser, RegistryView.Default, "HKCU", result);
        return result.ToArray();
    }

    private static void ReadUninstallHive(RegistryHive hive, RegistryView view, string label, List<UninstallEntryInfo> result)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var un = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (un is null) return;
            foreach (var subName in un.GetSubKeyNames())
            {
                try
                {
                    using var sk = un.OpenSubKey(subName);
                    if (sk is null) continue;
                    var display = Convert.ToString(sk.GetValue("DisplayName")) ?? "";
                    var unstr = Convert.ToString(sk.GetValue("UninstallString")) ?? "";
                    if (display.Length == 0 && unstr.Length == 0) continue;
                    var winInst = 0;
                    try { winInst = Convert.ToInt32(sk.GetValue("WindowsInstaller") ?? 0); } catch { }
                    result.Add(new UninstallEntryInfo(label, subName, display,
                        Convert.ToString(sk.GetValue("DisplayVersion")) ?? "",
                        Convert.ToString(sk.GetValue("Publisher")) ?? "",
                        Convert.ToString(sk.GetValue("InstallLocation")) ?? "",
                        unstr, winInst));
                }
                catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { }
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or PlatformNotSupportedException) { }
    }
}

/// <summary>Safe persistence of install tracking sessions in WcPaths/InstallSnapshots.
/// Max 20 completed sessions; strict 32-hex file names so foreign files are never touched.</summary>
public sealed class InstallSnapshotStore
{
    public const int MaxCompletedSessions = 20;
    public const int MaxFileBytes = 64 * 1024 * 1024;

    private static readonly Regex CompletedName = new(@"^[0-9a-f]{32}\.json$", RegexOptions.CultureInvariant);
    private static readonly Regex MetaName = new(@"^[0-9a-f]{32}\.meta\.json$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly string _dir;

    public InstallSnapshotStore(string? dirOverride = null)
    {
        _dir = dirOverride ?? Path.Combine(WcPaths.DefaultRoot, "InstallSnapshots");
    }

    public string DirectoryPath => _dir;

    public void SaveDraftBefore(string trackingId, InstallSnapshot before)
    {
        var id = NormalizeId(trackingId);
        WriteJson(Path.Combine(_dir, id + ".draft.json"), new InstallDraftDocument(id, before));
    }

    public void Save(InstallTrackingSession session) => Save(session, null);

    public void Save(InstallTrackingSession session, InstallDiffResult? computed)
    {
        ArgumentNullException.ThrowIfNull(session);
        var id = NormalizeId(session.TrackingId);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(session, JsonOptions);
        if (bytes.Length > MaxFileBytes)
            throw new IOException($"Snapshot session JSON exceeds {MaxFileBytes} bytes.");
        SafeFileOps.WriteAllBytesNoFollow(Path.Combine(_dir, id + ".json"), bytes);

        var diff = computed ?? session.ComputeDiff();
        var summary = new SnapshotSessionSummary(id, session.FinishedUtc, session.InstallerPath,
            session.InstallerSignature, session.StoppedEarly, diff.AddedRootFolders.Length);
        WriteJson(Path.Combine(_dir, id + ".meta.json"), summary);

        DiscardDraft(id);
        Rotate();
    }

    public void DiscardDraft(string trackingId)
    {
        var id = NormalizeId(trackingId);
        var draft = Path.Combine(_dir, id + ".draft.json");
        try
        {
            if (File.Exists(draft) && !SafeFileOps.IsReparsePoint(draft))
            {
                SafeFileOps.VerifyExistingTargetSafe(draft);
                File.Delete(draft);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public bool TryLoad(string trackingId, out InstallTrackingSession? session, out string? reason)
    {
        session = null;
        reason = null;
        string normalizedId;
        string path;
        try { normalizedId = NormalizeId(trackingId); path = Path.Combine(_dir, normalizedId + ".json"); }
        catch { reason = "invalid tracking id"; return false; }
        try
        {
            if (!File.Exists(path) || SafeFileOps.IsReparsePoint(path)) { reason = "файл снимка не найден или ссылка"; return false; }
            if (new FileInfo(path).Length > MaxFileBytes) { reason = "файл снимка превышает 64 МБ"; return false; }
            var bytes = SafeFileOps.ReadAllBytesNoFollowLimited(path, MaxFileBytes);
            session = JsonSerializer.Deserialize<InstallTrackingSession>(bytes, JsonOptions);
            if (session is null) { reason = "пустой JSON снимка"; return false; }
            if (!string.Equals(session.TrackingId, normalizedId, StringComparison.OrdinalIgnoreCase))
            {
                session = null;
                reason = "несовпадение TrackingId снимка";
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            reason = ex.Message;
            return false;
        }
    }

    public IReadOnlyList<SnapshotSessionSummary> ListCompleted()
    {
        var list = new List<SnapshotSessionSummary>();
        try
        {
            if (!Directory.Exists(_dir)) return list;
            foreach (var file in Directory.EnumerateFiles(_dir, "*.meta.json"))
            {
                var name = Path.GetFileName(file);
                if (!MetaName.IsMatch(name) || SafeFileOps.IsReparsePoint(file)) continue;
                try
                {
                    using var fs = SafeFileOps.OpenLocalRead(file);
                    if (fs.Length > 64 * 1024) continue;
                    using var ms = new MemoryStream();
                    fs.CopyTo(ms);
                    var s = JsonSerializer.Deserialize<SnapshotSessionSummary>(ms.ToArray(), JsonOptions);
                    if (s is not null) list.Add(s);
                }
                catch { }
            }
        }
        catch { }
        return list.OrderByDescending(x => x.FinishedUtc).ToArray();
    }

    private void Rotate()
    {
        try
        {
            var completed = Directory.EnumerateFiles(_dir, "*.json")
                .Where(f => CompletedName.IsMatch(Path.GetFileName(f)))
                .Select(f => new FileInfo(f))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .ToList();
            foreach (var old in completed.Skip(MaxCompletedSessions))
            {
                try
                {
                    if (SafeFileOps.IsReparsePoint(old.FullName)) continue;
                    File.Delete(old.FullName);
                    var meta = Path.Combine(_dir, old.Name[..^5] + ".meta.json");
                    if (File.Exists(meta) && !SafeFileOps.IsReparsePoint(meta)) File.Delete(meta);
                }
                catch { /* rotation best-effort */ }
            }
        }
        catch { }
    }

    private void WriteJson<T>(string path, T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        if (bytes.Length > MaxFileBytes) throw new IOException($"Snapshot JSON exceeds {MaxFileBytes} bytes.");
        SafeFileOps.WriteAllBytesNoFollow(path, bytes);
    }

    private static string NormalizeId(string trackingId)
    {
        if (!Guid.TryParseExact((trackingId ?? "").Trim(), "N", out var g)) throw new ArgumentException("TrackingId must be a 32-hex GUID string.");
        return g.ToString("N");
    }

    private sealed record InstallDraftDocument(string TrackingId, InstallSnapshot Before);
}

public static class ProcessTreeMath
{
    public const int MaxTrackedProcesses = 5000;

    /// <summary>Includes rootPid and all transitive descendants (BFS, cycle-safe via visited set).</summary>
    public static HashSet<int> ComputeDescendantSet(IEnumerable<(int Pid, int ParentPid)> allProcesses, int rootPid)
    {
        var childrenByParent = BuildParentMap(allProcesses);
        var result = new HashSet<int> { rootPid };
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!childrenByParent.TryGetValue(cur, out var kids)) continue;
            foreach (var child in kids)
                if (result.Add(child)) queue.Enqueue(child);
        }
        return result;
    }

    /// <summary>Pure step: trackedPids ∪ childrenOf(trackedPids), capped at MaxTrackedProcesses.
    /// Keeps already-known tracked PIDs so children of an exited launcher stay attached.</summary>
    public static HashSet<int> StepTrackedPids(IEnumerable<(int Pid, int ParentPid)> allProcesses,
        IEnumerable<int> trackedPids, int maxTracked = MaxTrackedProcesses)
    {
        maxTracked = Math.Max(1, maxTracked);
        var childrenByParent = BuildParentMap(allProcesses);
        var result = new HashSet<int>();
        foreach (var id in trackedPids)
        {
            if (result.Count >= maxTracked) break;
            result.Add(id);
        }
        var queue = new Queue<int>(result);
        while (queue.Count > 0 && result.Count < maxTracked)
        {
            var cur = queue.Dequeue();
            if (!childrenByParent.TryGetValue(cur, out var kids)) continue;
            foreach (var child in kids)
            {
                if (result.Add(child))
                {
                    queue.Enqueue(child);
                    if (result.Count >= maxTracked) break;
                }
            }
        }
        return result;
    }

    private static Dictionary<int, List<int>> BuildParentMap(IEnumerable<(int Pid, int ParentPid)> allProcesses)
    {
        var map = new Dictionary<int, List<int>>();
        foreach (var (pid, parentPid) in allProcesses)
        {
            if (pid <= 0) continue;
            if (!map.TryGetValue(parentPid, out var list)) map[parentPid] = list = [];
            list.Add(pid);
        }
        return map;
    }
}

public static class LeftoverChangeGuard
{
    public static readonly TimeSpan GraceWindow = TimeSpan.FromMinutes(2);

    /// <summary>Pure user-data guard: true when files inside a new install folder were modified
    /// later than trackingFinishedUtc + 2 min, or new paths appeared that were absent in after.Dirs/files.</summary>
    public static bool HasUserDataChanges(DateTime trackingFinishedUtc, DateTime? latestFileWriteUtc,
        bool hasPathsNotInAfterSnapshot, out string reason)
    {
        if (hasPathsNotInAfterSnapshot)
        { reason = Loc.Tr("В папке есть файлы, которых не было в снимке сразу после установки."); return true; }
        if (latestFileWriteUtc is { } latest && latest > trackingFinishedUtc.Add(GraceWindow))
        {
            reason = Loc.Tr("В папке есть файлы, изменённые позже завершения установки (работали в приложении?).");
            return true;
        }
        reason = "";
        return false;
    }

    public static IReadOnlyList<CleanRule> BuildLeftoverRules(IEnumerable<string>? verifiedPaths)
    {
        var list = new List<CleanRule>();
        foreach (var raw in verifiedPaths ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            var index = list.Count;
            list.Add(new CleanRule
            {
                Id = UserCleanerImportService.InstallLeftoverPrefix + index,
                Category = "cleaning",
                Group = Loc.Tr("Остатки после установки (снимок)"),
                Title = Path.GetFileName(full),
                Risk = "low",
                DefaultSelected = false,
                RequiresAdmin = false,
                Verification = new CatalogVerification
                {
                    Evidence = "added top-level directory between pre/post install snapshots; user-selected",
                    VerifiedAt = "2026-12-27",
                    References = ["install snapshot diff"],
                },
                Paths = [new CleanPath { Path = full, MinAgeDays = 0 }],
            });
        }
        return list;
    }
}

public static class UninstallLaunchPlanner
{
    private static readonly Regex StrictGuidBraces = new(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$",
        RegexOptions.CultureInvariant);

    public const string FallbackSettingsUri = "ms-settings:appsfeatures";

    public static string ControlExePath => Path.Combine(Environment.SystemDirectory, "control.exe");
    public static string MsiExecPath => Path.Combine(Environment.SystemDirectory, "msiexec.exe");

    /// <summary>Never executes registry UninstallString. Strict {GUID} key name -> msiexec /x {guid}
    /// (interactive wizard, no /qn or /quiet). Anything else -> system control.exe appwiz.cpl.</summary>
    public static ProcessStartInfo BuildUninstallStartInfo(string? registryKeyName, out string modeDescription)
    {
        var leaf = (registryKeyName ?? "").Trim();
        if (StrictGuidBraces.IsMatch(leaf))
        {
            var guid = leaf.ToUpperInvariant();
            var psi = new ProcessStartInfo(MsiExecPath) { UseShellExecute = false };
            psi.ArgumentList.Add("/x");
            psi.ArgumentList.Add(guid);
            modeDescription = Loc.Tr("Штатный мастер удаления Windows Installer (без тихих флагов)");
            return psi;
        }
        var fallback = new ProcessStartInfo(ControlExePath) { UseShellExecute = false };
        fallback.ArgumentList.Add("appwiz.cpl");
        modeDescription = Loc.Tr("Системный апплет «Программы и компоненты» (appwiz.cpl)");
        return fallback;
    }
}

public static class InstallTrackerRunner
{
    public static bool ValidateInstallerPath(string? path, out string fullPath, out string reason)
    {
        fullPath = "";
        reason = "";
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) { reason = "Путь установщика должен быть абсолютным."; return false; }
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) { reason = "Сетевые установщики (UNC) не поддерживаются."; return false; }
        var ext = Path.GetExtension(path);
        if (!ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".msi", StringComparison.OrdinalIgnoreCase))
        { reason = "Установщик должен иметь расширение .exe или .msi."; return false; }
        fullPath = Path.GetFullPath(path);
        try
        {
            if (!File.Exists(fullPath)) { reason = "Файл установщика не найден."; return false; }
            if (SafeFileOps.IsReparsePoint(fullPath)) { reason = "Файл установщика является ссылкой (reparse point)."; return false; }
        }
        catch { reason = "Не удалось проверить файл установщика."; return false; }
        return true;
    }

    public static ProcessStartInfo BuildInstallerStartInfo(string fullPath)
    {
        fullPath = Path.GetFullPath(fullPath);
        if (fullPath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
            { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(fullPath)! };
            psi.ArgumentList.Add("/i");
            psi.ArgumentList.Add(fullPath);
            return psi;
        }
        return new ProcessStartInfo(fullPath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(fullPath)!,
        };
    }
}
