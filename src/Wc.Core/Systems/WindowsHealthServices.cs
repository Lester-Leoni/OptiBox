using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Wc.Core.Changes;
using Wc.Core.Platform;

namespace Wc.Core.Systems;

internal static class PowerShellProbe
{
    internal static string? RunJson(string script, int timeoutMs = 20_000)
    {
        var ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var full = "[Console]::OutputEncoding=[Text.Encoding]::UTF8; $ErrorActionPreference='SilentlyContinue'; " + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));
        var result = ProcessProbe.RunWithExit(ps,
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-EncodedCommand", encoded],
            timeoutMs);
        if (result is not { } ok || ok.ExitCode != 0) return null;
        var text = ok.Output.Trim();
        return text.Length == 0 ? null : text;
    }
}

public sealed record WindowsUpdateSnapshot(string LastDetect, string LastInstall, int PendingCount,
    string[] PendingTitles, string[] History, string ActiveHours, string PauseUntil, string? Error);

/// <summary>Read-only Windows Update view: registry timestamps + cached WUA search/history.
/// It never pauses updates or changes policies; pause/active-hours management stays in Windows Settings.</summary>
public static class WindowsUpdateService
{
    private static readonly Guid UpdateSessionClass = new("4CB43D7F-7EEE-4906-8698-60DA1C38F2FE");

    public static WindowsUpdateSnapshot Read()
    {
        var lastDetect = ReadReg(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\Results\Detect", "LastSuccessTime") ?? "";
        var lastInstall = ReadReg(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\Results\Install", "LastSuccessTime") ?? "";
        var activeStart = ReadRegInt(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", "ActiveHoursStart");
        var activeEnd = ReadRegInt(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", "ActiveHoursEnd");
        var activeHours = activeStart is { } s && activeEnd is { } e ? $"{s:D2}:00–{e:D2}:00" : "";
        var pauseUntil = ReadReg(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", "PauseUpdatesExpiryTime") ?? "";

        var pending = -1;
        var titles = new List<string>();
        var history = new List<string>();
        string? error = null;
        object? session = null, searcher = null, result = null, updates = null, entries = null;
        try
        {
            session = Activator.CreateInstance(Type.GetTypeFromCLSID(UpdateSessionClass, throwOnError: true)!)!;
            searcher = ((dynamic)session).CreateUpdateSearcher();
            ((dynamic)searcher).Online = false;
            result = ((dynamic)searcher).Search("IsInstalled=0 AND IsHidden=0 AND Type='Software'");
            if ((int)((dynamic)result).ResultCode == 2)
            {
                updates = ((dynamic)result).Updates;
                pending = Math.Min(100, (int)((dynamic)updates).Count);
                for (var i = 0; i < pending; i++)
                {
                    var title = (string?)((dynamic)updates).Item(i).Title;
                    if (!string.IsNullOrWhiteSpace(title)) titles.Add(title!);
                }
            }
            else error = Loc.Tr("Windows Update не вернул список ожидающих обновлений.");

            try
            {
                entries = ((dynamic)searcher).QueryHistory(0, 10);
                var count = Math.Min(10, (int)((dynamic)entries).Count);
                for (var i = 0; i < count; i++)
                {
                    dynamic entry = ((dynamic)entries).Item(i);
                    var title = (string?)entry.Title ?? "";
                    var date = entry.Date is DateTime dt ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "";
                    var code = (int)entry.ResultCode == 2 ? Loc.Tr("успешно") : Loc.Tr($"код {entry.ResultCode}");
                    history.Add($"{date} · {title} · {code}");
                }
            }
            catch { /* history is optional */ }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            Release(entries); Release(updates); Release(result); Release(searcher); Release(session);
        }

        return new WindowsUpdateSnapshot(lastDetect, lastInstall, pending, titles.Take(10).ToArray(),
            history.ToArray(), activeHours, pauseUntil, error);
    }

    private static void Release(object? value)
    {
        if (value is null) return;
        try { if (Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); } catch { }
    }

    private static string? ReadReg(string subKey, string name)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(subKey, writable: false);
            return key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
        }
        catch { return null; }
    }

    private static int? ReadRegInt(string subKey, string name)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(subKey, writable: false);
            return key?.GetValue(name) is int i ? i : null;
        }
        catch { return null; }
    }
}

public sealed record DriverRow(string DeviceName, string DriverVersion, string DriverDate,
    string Manufacturer, string DeviceClass, string InfName);

/// <summary>Read-only inventory of signed PnP drivers (CIM). No installation or deletion here.</summary>
public static class DriverInventoryService
{
    public static IReadOnlyList<DriverRow> ReadInstalled()
    {
        const string script = "Get-CimInstance Win32_PnPSignedDriver | " +
            "Select-Object DeviceName,DriverVersion,DriverDate,Manufacturer,DeviceClass,InfName | " +
            "ConvertTo-Json -Compress";
        var json = PowerShellProbe.RunJson(script, 25_000);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var rows = new List<DriverRow>();
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var item in doc.RootElement.EnumerateArray()) rows.Add(Parse(item));
            else if (doc.RootElement.ValueKind == JsonValueKind.Object) rows.Add(Parse(doc.RootElement));
            return rows.Where(r => !string.IsNullOrWhiteSpace(r.DeviceName))
                .OrderBy(r => r.DeviceClass, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(r => r.DeviceName, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
        catch (JsonException) { return []; }
    }

    private static DriverRow Parse(JsonElement e) => new(
        Text(e, "DeviceName"), Text(e, "DriverVersion"), Text(e, "DriverDate"),
        Text(e, "Manufacturer"), Text(e, "DeviceClass"), Text(e, "InfName"));

    private static string Text(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var p) || p.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return "";
        return p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : p.ToString();
    }

    public static readonly IReadOnlyList<(string Name, string Uri)> OemLinks =
    [
        ("Intel Driver & Support Assistant", "https://www.intel.com/content/www/us/en/support/detect.html"),
        ("NVIDIA Drivers", "https://www.nvidia.com/Download/index.aspx"),
        ("AMD Drivers & Support", "https://www.amd.com/en/support"),
        ("Realtek", "https://www.realtek.com/Download/List?cate_id=44"),
        ("Dell Support", "https://www.dell.com/support/home/"),
        ("HP Support", "https://support.hp.com/drivers"),
        ("Lenovo Support", "https://pcsupport.lenovo.com/"),
    ];
}

public sealed record OsRepairStatus(string Dirty, string[] Disks, string[] Minidumps,
    string[] RecentErrors, string? Error);

/// <summary>Read-only OS health snapshot: dirty-bit, disks, minidumps and recent System errors.</summary>
public static class OsRepairStatusService
{
    public static OsRepairStatus Read()
    {
        const string script = """
            $dirty = $null
            $dirtyNote = ''
            $sysDrive = $env:SystemDrive
            if ([string]::IsNullOrWhiteSpace($sysDrive)) { $sysDrive = 'C:' } else { $sysDrive = $sysDrive.TrimEnd('\') }
            try {
                $raw = & fsutil.exe dirty query $sysDrive 2>&1
                $code = $LASTEXITCODE
                $text = ($raw | Out-String).Trim()
                $dirtyNote = $text
                if ($code -eq 0 -and $text.Length -gt 0) {
                    if ($text -match '(?i)NOT\s+Dirty' -or $text -match 'не\s+грязн') { $dirty = $false }
                    elseif ($text -match '(?i)\bis\s+Dirty\b' -or $text -match 'грязн') { $dirty = $true }
                    else { $dirtyNote = 'unrecognized fsutil output: ' + $text }
                } else { $dirtyNote = "fsutil exit code $code: $text" }
            } catch { $dirtyNote = $_.Exception.Message }
            $disks = @(Get-CimInstance Win32_DiskDrive | Select-Object Model,Status,Size)
            $dumps = @(Get-ChildItem "$env:SystemRoot\Minidump" -Filter *.dmp -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 5 Name,LastWriteTime,Length)
            $events = @(Get-WinEvent -FilterHashtable @{LogName='System';Level=1,2;StartTime=(Get-Date).AddDays(-3)} -MaxEvents 8 -ErrorAction SilentlyContinue | Select-Object TimeCreated,ProviderName,Id,LevelDisplayName,Message)
            $result = [ordered]@{ Dirty=$dirty; DirtyDetail=$dirtyNote; Disks=@($disks); Minidumps=@($dumps); RecentErrors=@($events) }
            ConvertTo-Json -InputObject $result -Depth 4 -Compress
            """;
        var json = PowerShellProbe.RunJson(script, 25_000);
        if (string.IsNullOrWhiteSpace(json))
            return new OsRepairStatus(Loc.Tr("н/д"), [], [], [], Loc.Tr("Не удалось получить состояние системы."));
        return ParseStatusJson(json);
    }

    internal static OsRepairStatus ParseStatusJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new OsRepairStatus(Loc.Tr("н/д"), [], [], [], Loc.Tr("Некорректный формат ответа диагностики."));
            var dirty = Loc.Tr("н/д");
            string? note = null;
            if (root.TryGetProperty("DirtyDetail", out var dd) && dd.ValueKind == JsonValueKind.String)
            {
                var rawNote = dd.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(rawNote) &&
                    (rawNote.StartsWith("fsutil exit code", StringComparison.OrdinalIgnoreCase) ||
                     rawNote.StartsWith("unrecognized", StringComparison.OrdinalIgnoreCase)))
                    note = rawNote.Length <= 200 ? rawNote : rawNote[..200];
            }
            if (root.TryGetProperty("Dirty", out var d))
                dirty = d.ValueKind == JsonValueKind.True ? Loc.Tr("Да")
                    : d.ValueKind == JsonValueKind.False ? Loc.Tr("Нет") : Loc.Tr("н/д");
            var disks = new List<string>();
            foreach (var x in Items(root, "Disks"))
                disks.Add($"{T(x, "Model")} — {T(x, "Status")} ({ByteSize.Format(ToLong(x, "Size"))})");
            var dumps = new List<string>();
            foreach (var x in Items(root, "Minidumps"))
                dumps.Add($"{T(x, "Name")} — {T(x, "LastWriteTime")} ({ByteSize.Format(ToLong(x, "Length"))})");
            var errors = new List<string>();
            foreach (var x in Items(root, "RecentErrors"))
                errors.Add($"{T(x, "TimeCreated")} · {T(x, "ProviderName")} ({T(x, "Id")}): {Shorten(T(x, "Message"))}");
            return new OsRepairStatus(dirty, disks.ToArray(), dumps.ToArray(), errors.ToArray(), note);
        }
        catch (JsonException ex)
        {
            return new OsRepairStatus(Loc.Tr("н/д"), [], [], [], ex.Message);
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var value)) yield break;
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) yield return item;
        else if (value.ValueKind == JsonValueKind.Object) yield return value;
    }

    private static string T(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var p) || p.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return "";
        return p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : p.ToString();
    }

    private static long ToLong(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.TryGetInt64(out var value) ? value : 0;

    private static string Shorten(string text)
    {
        var flat = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return flat.Length <= 140 ? flat : flat[..140] + "…";
    }
}

public sealed record PowerPlanInfo(string Guid, string Name, bool Active);

/// <summary>Read-only power-plan list and battery report export (powercfg).</summary>
public static partial class PowerPlanService
{
    [GeneratedRegex(@"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\s*(?:\((.*?)\))?")]
    private static partial Regex PlanRegex();

    public static IReadOnlyList<PowerPlanInfo> List()
    {
        var exe = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
        var result = ProcessProbe.RunWithExit(exe, ["/list"], 15_000);
        if (result is not { ExitCode: 0 } ok) return [];
        var plans = new List<PowerPlanInfo>();
        foreach (var line in ok.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var m = PlanRegex().Match(line);
            if (!m.Success) continue;
            var active = line.TrimStart().StartsWith('*');
            var name = m.Groups[2].Success ? m.Groups[2].Value.Trim() : m.Groups[1].Value;
            plans.Add(new PowerPlanInfo(m.Groups[1].Value.ToLowerInvariant(), name, active));
        }
        return plans;
    }

    public static (bool Ok, string Detail) BatteryReport(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            return (false, Loc.Tr("Выберите локальный файл .html для отчёта о батарее."));
        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir)) return (false, Loc.Tr("Недопустимая папка отчёта."));
        try { SafeFileOps.EnsureSafeDirectory(dir); }
        catch (Exception ex) { return (false, ex.Message); }
        var exe = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
        var result = ProcessProbe.RunWithExit(exe, ["/batteryreport", "/output", path], 30_000);
        return result is { ExitCode: 0 }
            ? (true, Loc.Tr($"Отчёт о батарее сохранён: {path}"))
            : (false, Loc.Tr("powercfg не сформировал отчёт о батарее."));
    }
}

public sealed record PowerPlanOpData(string Guid);

public sealed class PowerPlanRevertStep : IRevertStep
{
    private readonly PowerPlanOpData _before;
    private readonly PowerPlanOpData _after;
    public PowerPlanRevertStep(PowerPlanOpData before, PowerPlanOpData after) { _before = before; _after = after; }
    public string Description => $"power plan -> {_before.Guid}";

    public RevertOutcome Revert()
    {
        if (!Guid.TryParse(_before.Guid, out var beforeId) || !Guid.TryParse(_after.Guid, out var afterId)) return RevertOutcome.Failed;
        var live = PowerPlanService.List().FirstOrDefault(p => p.Active)?.Guid;
        if (live is null) return RevertOutcome.Failed;
        if (Guid.TryParse(live, out var liveId) && liveId == beforeId) return RevertOutcome.AlreadyRestored;
        if (!Guid.TryParse(live, out liveId) || liveId != afterId) return RevertOutcome.Conflict;
        var exe = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
        var run = ProcessProbe.RunWithExit(exe, ["/setactive", beforeId.ToString("D")], 15_000);
        if (run is not { ExitCode: 0 }) return RevertOutcome.Failed;
        var verify = PowerPlanService.List().FirstOrDefault(p => p.Active)?.Guid;
        return verify is not null && Guid.TryParse(verify, out var vid) && vid == beforeId ? RevertOutcome.Restored : RevertOutcome.Failed;
    }
}

public sealed record ServiceRow(string Name, string DisplayName, string State, string StartMode);
public sealed record ScheduledTaskRow(string TaskName, string TaskPath, string State);

/// <summary>Read-only service and non-Microsoft scheduled-task inventory for the Windows Center.</summary>
public static class ServiceInventoryService
{
    public static IReadOnlyList<ServiceRow> Read()
    {
        const string script = "Get-CimInstance Win32_Service | Select-Object Name,DisplayName,State,StartMode | ConvertTo-Json -Compress";
        var json = PowerShellProbe.RunJson(script, 25_000);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var rows = new List<ServiceRow>();
            void Add(JsonElement e) => rows.Add(new(Text(e, "Name"), Text(e, "DisplayName"), Text(e, "State"), Text(e, "StartMode")));
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var item in doc.RootElement.EnumerateArray()) Add(item);
            else if (doc.RootElement.ValueKind == JsonValueKind.Object) Add(doc.RootElement);
            return rows.Where(r => r.Name.Length > 0)
                .OrderBy(r => r.DisplayName.Length > 0 ? r.DisplayName : r.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        catch (JsonException) { return []; }
    }

    public static IReadOnlyList<ScheduledTaskRow> ReadScheduledTasks()
    {
        const string script = "Get-ScheduledTask | Where-Object { $_.TaskPath -notlike '\\Microsoft\\*' } | " +
            "Select-Object TaskName,TaskPath,State | ConvertTo-Json -Compress";
        var json = PowerShellProbe.RunJson(script, 25_000);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var rows = new List<ScheduledTaskRow>();
            void Add(JsonElement e) => rows.Add(new(Text(e, "TaskName"), Text(e, "TaskPath"), Text(e, "State")));
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var item in doc.RootElement.EnumerateArray()) Add(item);
            else if (doc.RootElement.ValueKind == JsonValueKind.Object) Add(doc.RootElement);
            return rows.Where(r => r.TaskPath.Length > 0 && r.TaskName.Length > 0)
                .OrderBy(r => r.TaskPath, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(r => r.TaskName, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        catch (JsonException) { return []; }
    }

    private static string Text(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var p) || p.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return "";
        return p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : p.ToString();
    }
}

public sealed record UpdateHistoryEntry(DateTime Utc, string Source, string Title, bool Installed, string Detail);

/// <summary>Local update history for the Windows Center (best-effort JSONL, no PII beyond titles).</summary>
public static class UpdateHistoryService
{
    public static string FilePath => Path.Combine(WcPaths.LogDir(), "update-history.jsonl");

    public static void Record(string source, string title, bool installed, string detail)
    {
        try
        {
            SafeFileOps.EnsureSafeDirectory(WcPaths.LogDir());
            var line = JsonSerializer.Serialize(new UpdateHistoryEntry(DateTime.UtcNow, source, title, installed, detail));
            SafeFileOps.AppendLineRotated(FilePath, line, 1_000_000, 3);
        }
        catch { /* history is best-effort */ }
    }

    public static IReadOnlyList<UpdateHistoryEntry> Read(int max = 50)
    {
        try
        {
            if (!File.Exists(FilePath) || SafeFileOps.IsReparsePoint(FilePath)) return [];
            using var fs = SafeFileOps.OpenLocalRead(FilePath);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var lines = new List<UpdateHistoryEntry>();
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    if (JsonSerializer.Deserialize<UpdateHistoryEntry>(line) is { } entry) lines.Add(entry);
                }
                catch (JsonException) { /* skip a broken line */ }
            }
            return lines.OrderByDescending(e => e.Utc).Take(max).ToArray();
        }
        catch { return []; }
    }
}
