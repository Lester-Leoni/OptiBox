using Wc.Core.Platform;

namespace Wc.Core.Systems;

/// <summary>W6: scheduled maintenance through the Task Scheduler COM API. The task lives ONLY in
/// the dedicated folder \OptiBox\ and its action is fixed: the same exe with a closed CLI verb
/// and a closed preset. No user-supplied arguments ever reach the command line. Created only
/// after explicit opt-in; removed on disable/uninstall.</summary>
public static class ScheduledMaintenanceService
{
    public const string FolderName = "OptiBox";
    public const string TaskName = "OptiBox Maintenance";
    public const string TaskPath = @"\OptiBox\OptiBox Maintenance";

    /// <summary>W6: a scheduled run is UNATTENDED, so it is fixed to the safe preset (low-risk
    /// rules only, recycle bin). standard/advanced presets stay manual-only - the plan forbids
    /// automatic deletion beyond safe.</summary>
    public const string ScheduledPreset = "safe";

    public static readonly IReadOnlyList<string> Presets = [ScheduledPreset];

    public static bool IsValidPreset(string? preset) => string.Equals(preset, ScheduledPreset, StringComparison.Ordinal);

    /// <summary>The only command line the task may ever run.</summary>
    public static string BuildArguments(string preset) =>
        IsValidPreset(preset)
            ? $"--cli maintenance run --preset {ScheduledPreset} --yes"
            : throw new InvalidOperationException("scheduled maintenance runs the safe preset only");

    public static string CliRequired => Loc.Tr("Для расписания нужен CLI. Включите CLI или отключите расписание.");
    public static bool NeedsTimer(bool checks, bool schedule) => checks || schedule;
    internal enum TaskPresence { Unknown, Missing, Present }

    public static bool IsInstalled() => Inspect() == TaskPresence.Present;

    internal static TaskPresence Inspect()
    {
        var com = new List<object>();
        try
        {
            dynamic svc = Track((object)Connect(), com)!;
            dynamic root = Track((object)(svc.GetFolder("\\")), com)!;
            try
            {
                dynamic folder = Track((object)(root.GetFolder(FolderName)), com)!;
                dynamic task = Track((object?)(folder.GetTask(TaskName)), com)!;
                return task is null ? TaskPresence.Unknown : TaskPresence.Present;
            }
            catch (Exception ex) when (ex.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070003))
            { return TaskPresence.Missing; }
        }
        catch { return TaskPresence.Unknown; }
        finally { ReleaseAll(com); }
    }

    public static (bool Ok, string Detail) Configure(Settings.AppSettings settings, string exePath) =>
        settings.ScheduledMaintenanceEnabled
            ? settings.FeatureFlags.EnableCli
                ? Install(exePath, ScheduledPreset, settings.ScheduledMaintenanceHour, settings.ScheduledMaintenanceDays)
                : (false, CliRequired)
            : Uninstall();

    public static (bool Ok, string Detail) Install(string exePath, string preset, int hour, int days = 1)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !Path.IsPathFullyQualified(exePath) || !File.Exists(exePath))
            return (false, Loc.Tr("Не найден исполняемый файл OptiBox.exe."));
        if (!IsValidPreset(preset)) return (false, Loc.Tr("Недопустимый пресет обслуживания."));
        hour = Math.Clamp(hour, 0, 23);
        days = Math.Clamp(days, 1, 7);
        // Scheduled unattended runs point to a persistent executable, never a USB/removable volume.
        try
        {
            var rootPath = Path.GetPathRoot(exePath) ?? "";
            var drive = new DriveInfo(rootPath);
            if (drive.DriveType != DriveType.Fixed)
                return (false, Loc.Tr("Для расписания укажите OptiBox на фиксированном диске, а не на USB/съёмном носителе."));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return (false, Loc.Tr($"Не удалось проверить расположение исполняемого файла: {ex.Message}"));
        }
        var com = new List<object>();
        try
        {
            dynamic svc = Track((object)Connect(), com)!;
            dynamic root = Track((object)(svc.GetFolder("\\")), com)!;
            dynamic folder;
            try { folder = Track((object)(root.GetFolder(FolderName)), com)!; }
            catch { folder = Track((object)(root.CreateFolder(FolderName, null)), com)!; }

            dynamic def = Track((object)(svc.NewTask(0)), com)!;
            def.RegistrationInfo.Description = Loc.Tr("Плановая очистка OptiBox (задача создана пользователем в OptiBox; удаляется при выключении или деинсталляции).");
            def.RegistrationInfo.Author = "OptiBox";
            def.Settings.Enabled = true;
            def.Settings.StartWhenAvailable = true;
            def.Settings.DisallowStartIfOnBatteries = false;
            def.Settings.StopIfGoingOnBatteries = false;
            def.Settings.ExecutionTimeLimit = "PT1H";
            def.Settings.MultipleInstances = 2; // TASK_INSTANCES_IGNORE_NEW
            def.Principal.LogonType = 3; // TASK_LOGON_INTERACTIVE_TOKEN
            def.Principal.RunLevel = 0;  // least privilege

            dynamic trigger = Track((object)(def.Triggers.Create(2)), com)!; // TASK_TRIGGER_DAILY
            var start = DateTime.Today.AddHours(hour);
            if (start <= DateTime.Now) start = start.AddDays(1);
            trigger.StartBoundary = start.ToString("yyyy-MM-ddTHH:mm:ss");
            trigger.DaysInterval = (short)days;
            trigger.Enabled = true;

            dynamic action = Track((object)(def.Actions.Create(0)), com)!; // TASK_ACTION_EXEC
            action.Path = exePath;
            action.Arguments = BuildArguments(preset);
            action.WorkingDirectory = Path.GetDirectoryName(exePath) ?? "";

            Track((object?)(folder.RegisterTaskDefinition(TaskName, def, 6, null, null, 3, null)), com);
            var schedule = days == 1 ? Loc.Tr("ежедневно") : Loc.Tr($"каждые {days} дн.");
            return (true, Loc.Tr($"Плановая очистка включена: {schedule} в {hour:D2}:00, пресет «{preset}»."));
        }
        catch (Exception ex)
        {
            return (false, Loc.Tr($"Не удалось создать задачу Планировщика: {ex.Message}"));
        }
        finally { ReleaseAll(com); }
    }

    public static (bool Ok, string Detail) Uninstall()
    {
        var result = RemoveConfirmed(Inspect, DeleteTask);
        if (result.Ok) TryDeleteOwnFolder();
        return result;
    }

    internal static (bool Ok, string Detail) RemoveConfirmed(Func<TaskPresence> inspect, Action delete)
    {
        try
        {
            var state = inspect();
            if (state == TaskPresence.Missing)
                return (true, Loc.Tr("Плановая очистка уже была отключена — задача отсутствует."));
            if (state == TaskPresence.Unknown)
                return (false, Loc.Tr("Не удалось проверить состояние задачи. Повторите проверку."));
            delete();
            if (inspect() != TaskPresence.Missing)
                return (false, Loc.Tr("Планировщик не подтвердил удаление задачи."));
            return (true, Loc.Tr("Плановая очистка отключена, задача удалена."));
        }
        catch (Exception ex) { return (false, Loc.Tr($"Не удалось удалить задачу Планировщика: {ex.Message}")); }
    }

    private static void DeleteTask()
    {
        var com = new List<object>();
        try
        {
            dynamic svc = Track((object)Connect(), com)!;
            dynamic root = Track((object)(svc.GetFolder("\\")), com)!;
            dynamic folder = Track((object)(root.GetFolder(FolderName)), com)!;
            folder.DeleteTask(TaskName, 0);
        }
        finally { ReleaseAll(com); }
    }

    private static void TryDeleteOwnFolder()
    {
        var com = new List<object>();
        try
        {
            dynamic svc = Track((object)Connect(), com)!;
            dynamic root = Track((object)(svc.GetFolder("\\")), com)!;
            root.DeleteFolder(FolderName, 0);
        }
        catch { /* non-empty (other user tasks) or already absent: keep */ }
        finally { ReleaseAll(com); }
    }

    private static object? Track(object? value, List<object> list)
    {
        if (value is not null) list.Add(value);
        return value;
    }

    private static void ReleaseAll(List<object> items)
    {
        for (var i = items.Count - 1; i >= 0; i--)
        {
            try { if (System.Runtime.InteropServices.Marshal.IsComObject(items[i])) System.Runtime.InteropServices.Marshal.ReleaseComObject(items[i]); }
            catch { }
        }
        items.Clear();
    }

    // ---------------- W6: last-run state for the UI status and notifications ----------------

    /// <summary>Test seam: overrides the state file location (tests never touch the real log dir).</summary>
    public static string? StatePathOverride { get; set; }

    public static string StatePath => StatePathOverride ?? Path.Combine(WcPaths.LogDir(), "last-maintenance.json");

    public static void RecordRun(string preset, int recycled, long recycledBytes) =>
        RecordRun(LastMaintenanceRun.Create("maintenance", preset, false, "ok", recycled, recycledBytes, false));

    public static void RecordRun(LastMaintenanceRun run)
    {
        try
        {
            SafeFileOps.EnsureSafeDirectory(Path.GetDirectoryName(StatePath) ?? WcPaths.LogDir());
            var path = run.Source == "clean" ? StatePath + ".manual.json" : StatePath;
            SafeFileOps.WriteAllTextNoFollow(path, System.Text.Json.JsonSerializer.Serialize(run));
        }
        catch { /* best-effort: the UI just will not show the last run */ }
    }

    public static LastMaintenanceRun? ReadLastRun()
    {
        try
        {
            if (!File.Exists(StatePath) || SafeFileOps.IsReparsePoint(StatePath)) return null;
            return System.Text.Json.JsonSerializer.Deserialize<LastMaintenanceRun>(
                SafeFileOps.ReadAllBytesNoFollowLimited(StatePath, 64 * 1024));
        }
        catch
        {
            return null;
        }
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

public sealed record LastMaintenanceRun(DateTime Utc, string Preset, int Recycled, long RecycledBytes)
{
    public string? Source { get; init; }
    public string? Mode { get; init; }
    public string? Status { get; init; }
    public int Permanent { get; init; }
    public long FreedBytes { get; init; }
    public bool Truncated { get; init; }

    public static LastMaintenanceRun Create(string verb, string preset, bool permanent, string status,
        int count, long bytes, bool truncated) =>
        new(DateTime.UtcNow, preset, permanent ? 0 : count, permanent ? 0 : bytes)
        {
            Source = verb, Status = status, Mode = permanent ? "Permanent" : "Recycle",
            Permanent = permanent ? count : 0, FreedBytes = permanent ? bytes : 0, Truncated = truncated,
        };

    public string Describe()
    {
        var when = Utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        if (Source is null || Mode is null) return Loc.Tr($"Очистка {when}: источник и режим неизвестны.");
        var detail = Mode == "Permanent"
            ? Loc.Tr($"Удалено безвозвратно: {Permanent} ({ByteSize.Format(FreedBytes)}).")
            : Loc.Tr($"В Корзину: {Recycled} ({ByteSize.Format(RecycledBytes)}).");
        return $"{Source} · {when} · {Preset} · {Status} · {detail}" +
            (Truncated ? " " + Loc.Tr("Сканирование неполное.") : "");
    }
}
