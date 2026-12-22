using System.Diagnostics;
using Microsoft.Win32;
using Wc.Core.Primitives;

namespace Wc.Core.Status;

/// <summary>One dashboard card value.</summary>
public sealed record SystemStatus(
    string DefenderRealtime,   // "ВКЛ" | "ВЫКЛ" | "н/д"
    string Tamper,             // "ВКЛ" | "ВЫКЛ" | "н/д"
    int TelemetryActive,
    int TelemetryTotal,
    bool GuardPoliciesPresent,
    double FreeGbC,
    string LastRestorePoint,   // "—", не создано | дата
    int JournalSessions,
    bool RebootPending,        // P1-1: Windows waits for a restart
    string RebootExplanation)  // "не требуется" | "требуется: ..."
{
    /// <summary>P1-8: the raw Defender bit (1 on, 0 off, -1 unknown). The texts above are
    /// localized, so logic must never compare them - it reads these.</summary>
    public int DefenderRealtimeBit { get; init; } = -1;

    /// <summary>P1-8: the raw tamper-protection bit, same rules as <see cref="DefenderRealtimeBit"/>.</summary>
    public int TamperBit { get; init; } = -1;

    /// <summary>Unknown states, distinct from tasks that do not exist on this Windows build.</summary>
    public int TelemetryUnreadable { get; init; }

    public IReadOnlyList<StorageVolume> Volumes { get; init; } = [];

    public string FreeGbText => FreeGbC >= 0 ? Loc.Tr($"{FreeGbC:F1} ГБ") : Loc.Tr("н/д");
}

/// <summary>
/// Read-only status provider for the dashboard. Everything runs in-process (no UAC):
/// Defender state via a 10-second PowerShell probe (Get-MpComputerStatus works for
/// standard users; failure = honest "н/д"), telemetry via the Task Scheduler COM
/// reader, the rest via registry/DriveInfo/journal.
/// </summary>
public static class SystemStatusService
{
    private static readonly (string Folder, string Name)[] KnownTelemetryTasks =
    [
        (@"\Microsoft\Windows\Customer Experience Improvement Program\", "Consolidator"),
        (@"\Microsoft\Windows\Customer Experience Improvement Program\", "UsbCeip"),
        (@"\Microsoft\Windows\Application Experience\", "Microsoft Compatibility Appraiser"),
        (@"\Microsoft\Windows\Application Experience\", "ProgramDataUpdater"),
        (@"\Microsoft\Windows\Autochk\Proxy", "Proxy"),
        (@"\Microsoft\Windows\Feedback\Siuf\", "DmClient"),
        (@"\Microsoft\Windows\DiskDiagnostic\", "Microsoft-Windows-DiskDiagnosticDataCollector"),
    ];

    /// <summary>M-3: hard bound for every status probe.</summary>
    private const int ProbeTimeoutMs = 10_000;

    private static string PowerShellExe =>
        Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    public static SystemStatus Read(string? journalDir = null)
    {
        var (rtBit, tamperBit) = ReadDefenderBits();
        var rt = OnOffText(rtBit);
        var tamper = OnOffText(tamperBit);
        var (active, total, unreadable) = ReadTelemetryTasks(new TaskManager().ReadStates);
        var reboot = PendingReboot.Read();
        var volumes = StorageVolume.ReadLocal();
        var c = volumes.FirstOrDefault(volume => volume.Letter.Equals("C:", StringComparison.OrdinalIgnoreCase));
        var status = new SystemStatus(
            rt, tamper,
            active, total,
            GuardPresent(),
            c is null ? -1 : c.FreeBytes / (double)(1L << 30),
            LastRestorePoint(),
            CountJournalSessions(journalDir),
            reboot.Pending,
            reboot.Explanation)
        {
            DefenderRealtimeBit = rtBit,
            TamperBit = tamperBit,
            TelemetryUnreadable = unreadable,
            Volumes = volumes,
        };
        return status;
    }

    /// <summary>Display text for a probe bit (1/0/-1). Pure: no probing, so the dashboard and the
    /// tests agree on the wording.</summary>
    public static string OnOffText(int bit) => bit switch
    {
        1 => Loc.Tr("ВКЛ"),
        0 => Loc.Tr("ВЫКЛ"),
        _ => Loc.Tr("н/д"),
    };

    /// <summary>Actual Defender state: 1 = on, 0 = off, -1 = unknown (probe failed).
    /// The dashboard and the advanced controls share the same fail-closed provider.</summary>
    public static int DefenderRealtimeBit() => ReadDefenderBits().Rt;

    private static (int Rt, int Tp) ReadDefenderBits()
    {
        var s = DefenderControl.Read();
        return (ToBit(s.Realtime), ToBit(s.TamperProtected));
    }

    internal static int ToBit(bool? value) => value switch { true => 1, false => 0, _ => -1 };

    internal static (int Active, int Total, int Unreadable) ReadTelemetryTasks(
        Func<string, IReadOnlyList<TaskOpItem>> readStates)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var active = 0;
        var total = 0;
        var unreadable = 0;
        foreach (var (folder, name) in KnownTelemetryTasks)
        {
            var fullPath = folder.EndsWith('\\') ? folder + name : folder;
            if (!seen.Add(fullPath)) continue;
            try
            {
                var found = readStates(fullPath).FirstOrDefault(s => s.Path.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
                if (found is null) { unreadable++; continue; }
                total++;
                if (found.Enabled) active++;
            }
            catch (Exception ex) when (ex.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070003))
            {
                // Task Scheduler: task or containing folder not present on this Windows build.
            }
            catch
            {
                // RPC/permission errors are not evidence that telemetry is disabled.
                unreadable++;
            }
        }
        return (active, total, unreadable);
    }

    private static bool GuardPresent()
    {
        // M-2: the dashboard card must not lie. A policy that merely EXISTS but equals 0
        // is OFF, and Brave carries the same Chromium policy as Chrome/Edge - the Guard
        // feature sets all three, so "ВКЛЮЧЁН" requires all three with value 1.
        var probes = new List<(bool Existed, object? Raw)>(3);
        foreach (var path in new[]
                 {
                     @"HKLM:\SOFTWARE\Policies\Google\Chrome",
                     @"HKLM:\SOFTWARE\Policies\Microsoft\Edge",
                     @"HKLM:\SOFTWARE\Policies\BraveSoftware\Brave",
                 })
        {
            var v = RegistryService.ReadValue(path, "BlockExternalExtensions");
            probes.Add((v is { Existed: true }, v?.Raw));
        }
        return GuardActive(probes);
    }

    /// <summary>Pure decision behind the Guard card (unit-testable, M-2).</summary>
    internal static bool GuardActive(IEnumerable<(bool Existed, object? Raw)> probes) =>
        probes.All(p => p.Existed && IsOn(p.Raw));

    private static bool IsOn(object? raw) => raw switch
    {
        int i => i == 1,
        long l => l == 1,
        _ => false,
    };

    private static string LastRestorePoint()
    {
        // ASCII-only protocol codes avoid console-encoding mojibake (OEM vs UTF-8).
        // CreationTime from Get-ComputerRestorePoint is a WMI DATETIME string, so parse via
        // ManagementDateTimeConverter (same fix as RestorePointService §8).
        try
        {
            var script = "try { $p = Get-ComputerRestorePoint -ErrorAction Stop | Sort-Object SequenceNumber | Select-Object -Last 1; if ($p) { $t = [System.Management.ManagementDateTimeConverter]::ToDateTime($p.CreationTime); 'RP=OK;' + $t.ToString('yyyy-MM-dd HH:mm') } else { 'RP=NONE' } } catch { 'RP=NA' }";
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
            var outText = Wc.Core.Platform.ProcessProbe.Run(PowerShellExe,
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}", ProbeTimeoutMs)?.Trim();
            if (outText is null) return Loc.Tr("недоступно");
            if (outText.StartsWith("RP=OK;", StringComparison.Ordinal)) return outText[6..];
            if (outText == "RP=NONE") return Loc.Tr("точек нет");
            return Loc.Tr("недоступно");
        }
        catch
        {
            return Loc.Tr("недоступно");
        }
    }

    /// <summary>Item 20: an unreadable journal is NOT zero sessions - the caller
    /// distinguishes an honest 0 from an error (-1, rendered as 'н/д' by the UI).</summary>
    private static int CountJournalSessions(string? journalDir)
    {
        try
        {
            return new Journal.RevertJournal(journalDir).ListSessions().Count;
        }
        catch
        {
            return -1;
        }
    }
}
