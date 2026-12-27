using System.Runtime.InteropServices;
using System.Text.Json;
using Wc.Core.Changes;
using Wc.Core.Journal;

namespace Wc.Core.Primitives;

public sealed record TaskOpItem(string Path, bool Enabled);
public sealed record TaskOpData(List<TaskOpItem> Items);

/// <summary>
/// THE single write point for scheduled-task states, via the Task Scheduler COM API
/// (IRegisteredTask.Enabled is a typed bool - no localized schtasks CSV parsing, Kudu lesson).
/// Catalog paths: trailing backslash = folder (all tasks inside), otherwise a single task path.
/// </summary>
public sealed class TaskManager
{
    private readonly IJournalSink? _journal;
    public TaskManager(IJournalSink? journal = null) => _journal = journal;

    private const int HrNotFound = unchecked((int)0x80070002);
    private const int HrInvalidName = unchecked((int)0x8007007B);
    private const int HrAccessDenied = unchecked((int)0x80070005);

    public static bool IsValidSingleTaskPath(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && path.Length <= 512
        && path.StartsWith('\\')
        && !path.EndsWith('\\')
        && !path.Contains('/')
        && !path.Contains("..", StringComparison.Ordinal)
        && path.IndexOf('\0') < 0;

    /// <summary>Third-party task toggle guard for the interactive Startup tab:
    /// Windows/Microsoft built-in tasks under \Microsoft\ stay protected there.</summary>
    public static bool IsProtectedStartupTaskPath(string path) =>
        !IsValidSingleTaskPath(path)
        || path.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase);

    public List<TaskOpItem> ReadStates(string path)
    {
        dynamic svc = Connect();
        dynamic root = svc.GetFolder("\\");
        var items = new List<TaskOpItem>();
        // GetFolder rejects trailing backslashes (ERROR_INVALID_NAME) - strip them.
        if (path.EndsWith('\\'))
        {
            dynamic folder = root.GetFolder(path.TrimEnd('\\'));
            dynamic tasks = folder.GetTasks(1); // include hidden
            var count = (int)tasks.Count;
            for (var i = 1; i <= count; i++)
            {
                dynamic t = tasks.Item(i);
                items.Add(new TaskOpItem((string)t.Path, (bool)t.Enabled));
            }
        }
        else
        {
            var idx = path.LastIndexOf('\\');
            dynamic folder = root.GetFolder(path[..idx]);
            dynamic task = folder.GetTask(path[(idx + 1)..]);
            items.Add(new TaskOpItem((string)task.Path, (bool)task.Enabled));
        }
        return items;
    }

    public Change SetState(ChangeSet cs, string path, bool enable)
    {
        var targetDesc = $"task {(path.EndsWith('\\') ? "folder" : path)} -> {(enable ? "Enabled" : "Disabled")}";
        List<TaskOpItem> before;
        try
        {
            before = ReadStates(path);
        }
        catch (Exception ex) when (ex.HResult is HrNotFound or HrInvalidName)
        {
            // The dynamic COM binder maps HRESULTs to CLR exception types
            // (FileNotFoundException etc.), so classify by HResult, not by type.
            var na = new Change(ChangeKind.NotApplicable, targetDesc, "task or folder does not exist on this machine", null);
            cs.Add(na);
            return na;
        }
        catch (Exception ex) when (ex.HResult == HrAccessDenied)
        {
            var refused = new Change(ChangeKind.Refused, targetDesc, $"access denied: {ex.Message}", null);
            cs.Add(refused);
            return refused;
        }

        var affected = before.Where(t => t.Enabled != enable).ToList();
        if (affected.Count == 0)
        {
            var skip = new Change(ChangeKind.Skip, targetDesc, $"all {before.Count} task(s) already {(enable ? "enabled" : "disabled")}", null);
            cs.Add(skip);
            return skip;
        }

        var beforeData = new TaskOpData(before);
        var afterData = new TaskOpData(before.Select(t => t.Enabled == enable ? t : t with { Enabled = enable }).ToList());
        var entryId = _journal?.RecordPending("task", targetDesc, JsonSerializer.Serialize(beforeData),
            $"set {affected.Count} task(s) {(enable ? "enabled" : "disabled")}", JsonSerializer.Serialize(afterData));

        // item 14: per-task failures do not abort the folder - the surviving toggles stay
        // applied and the report shows the honest partial state instead of a fake Refused
        var toggled = 0;
        var failed = new List<string>();
        foreach (var item in affected)
        {
            try { SetSingle(item.Path, enable); toggled++; }
            catch (Exception ex) when (ex.HResult == HrAccessDenied) { failed.Add($"{item.Path} (access denied)"); }
            catch (Exception ex) when (ex.HResult is HrNotFound or HrInvalidName) { failed.Add($"{item.Path} (disappeared)"); }
        }

        // read-back verify: only the successfully toggled subset must match
        var live = ReadStates(path);
        var mismatches = live.Where(t => t.Enabled != enable).Select(t => t.Path).ToList();
        if (toggled == 0)
        {
            var reason = failed.Count > 0 ? $"access denied: {string.Join("; ", failed)}" : "no task changed";
            if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Refused");
            var refused = new Change(ChangeKind.Refused, targetDesc, reason, null);
            cs.Add(refused);
            return refused;
        }

        var step = new TaskRevertStep(beforeData, afterData);
        if (mismatches.Count > 0)
        {
            // item 14: partially applied - journalled Applied (the revert step carries the
            // before/after of every task), reported as Irreversible + error
            if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Applied");
            var partial = new Change(ChangeKind.Irreversible, targetDesc,
                $"{toggled} of {affected.Count} toggled; unconfirmed: {string.Join(", ", mismatches)}", step, true);
            cs.Add(partial);
            return partial;
        }

        if (failed.Count > 0)
        {
            // toggled verified, but some tasks refused - honest mixed report
            if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Applied");
            var mixed = new Change(ChangeKind.Change, targetDesc,
                $"{toggled} of {affected.Count} toggled; denied: {string.Join("; ", failed)}", step, isError: true);
            cs.Add(mixed);
            return mixed;
        }

        if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Applied");
        var change = new Change(ChangeKind.Change, targetDesc,
            $"was {affected.Count} task(s) toggled ({string.Join(", ", affected.Select(a => $"{a.Path}={(a.Enabled ? "on" : "off")}"))})", step);
        cs.Add(change);
        return change;
    }

    internal static void SetSingle(string taskPath, bool enable)
    {
        dynamic svc = Connect();
        dynamic root = svc.GetFolder("\\");
        var idx = taskPath.LastIndexOf('\\');
        dynamic folder = root.GetFolder(taskPath[..idx]);
        dynamic task = folder.GetTask(taskPath[(idx + 1)..]);
        task.Enabled = enable;
    }

    private static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service")
                   ?? throw new InvalidOperationException("Task Scheduler COM (Schedule.Service) is unavailable");
        dynamic svc = Activator.CreateInstance(type)!;
        svc.Connect();
        return svc;
    }
}

/// <summary>Conflict-aware revert of task states (per item: conflict wins over everything).</summary>
public sealed class TaskRevertStep : IRevertStep
{
    public TaskOpData Before { get; }
    public TaskOpData After { get; }

    public TaskRevertStep(TaskOpData before, TaskOpData after)
    {
        Before = before;
        After = after;
    }

    public string Description => $"tasks ({Before.Items.Count} item(s))";

    public RevertOutcome Revert()
    {
        var manager = new TaskManager();
        var live = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Before.Items)
        {
            var states = SafeRead(manager, item.Path);
            var found = states.FirstOrDefault(s => s.Path.Equals(item.Path, StringComparison.OrdinalIgnoreCase));
            if (found is not null) live[found.Path] = found.Enabled;
        }

        var conflicts = Before.Items.Where(b =>
            live.TryGetValue(b.Path, out var l) && l != b.Enabled
            && After.Items.FirstOrDefault(a => a.Path.Equals(b.Path, StringComparison.OrdinalIgnoreCase)) is { } a
            && l != a.Enabled).ToList();
        if (conflicts.Count > 0) return RevertOutcome.Conflict;

        // item 17: a task that existed in Before but is now MISSING was not "already
        // restored" - something deleted it; the revert cannot claim success
        var missing = Before.Items.Where(b => !live.ContainsKey(b.Path)).ToList();
        if (missing.Count > 0) return RevertOutcome.Failed;

        var toRestore = Before.Items.Where(b =>
            live.TryGetValue(b.Path, out var l)
            && After.Items.FirstOrDefault(a => a.Path.Equals(b.Path, StringComparison.OrdinalIgnoreCase)) is { } a
            && l == a.Enabled && l != b.Enabled).ToList();
        if (toRestore.Count == 0) return RevertOutcome.AlreadyRestored;

        foreach (var item in toRestore)
            TaskManager.SetSingle(item.Path, item.Enabled);

        var verify = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Before.Items)
        {
            var states = SafeRead(manager, item.Path);
            var found = states.FirstOrDefault(s => s.Path.Equals(item.Path, StringComparison.OrdinalIgnoreCase));
            if (found is not null) verify[found.Path] = found.Enabled;
        }
        var allRestored = Before.Items.All(b => verify.TryGetValue(b.Path, out var v) && v == b.Enabled);
        return allRestored ? RevertOutcome.Restored : RevertOutcome.Failed;
    }

    private static List<TaskOpItem> SafeRead(TaskManager manager, string path)
    {
        try { return manager.ReadStates(path); }
        catch { return []; }
    }
}
