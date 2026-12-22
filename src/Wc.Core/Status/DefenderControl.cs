using System.Text;
using Wc.Core.Platform;

namespace Wc.Core.Status;

public readonly record struct DefenderState(bool? Realtime, bool? TamperProtected)
{
    // Unknown and protected states never send a mutation.
    public bool CanSwitch => Realtime.HasValue && TamperProtected == false;
}

public enum DefenderSwitchResult { Verified, OpenWindowsSecurity, NotVerified }

public static class DefenderControl
{
    public const string SettingsUri = "windowsdefender://threatsettings";
    public static bool IsLegacyEntry(string id) =>
        id is "privacy.defender.realtime-off" or "privacy.defender.realtime-on";

    public static DefenderState Read() => Parse(ReadOutput(Run(
        "$s=Defender\\Get-MpComputerStatus -ErrorAction Stop; " +
        "if($s.AMRunningMode -eq 'Normal' -and $null -ne $s.RealTimeProtectionEnabled -and $null -ne $s.IsTamperProtected) " +
        "{ Write-Output ('STATE:{0}:{1}' -f [int]$s.RealTimeProtectionEnabled,[int]$s.IsTamperProtected) }")));

    private static string? ReadOutput((int ExitCode, string Output)? result) =>
        result is { ExitCode: 0 } valid ? valid.Output : null;

    internal static DefenderState Parse(string? output) => output?.Trim() switch
    {
        "STATE:1:0" => new(true, false),
        "STATE:0:0" => new(false, false),
        "STATE:1:1" => new(true, true),
        "STATE:0:1" => new(false, true),
        _ => default,
    };

    // Called only by the authenticated elevated broker. No registry fallback or tamper changes.
    internal static DefenderSwitchResult Change(bool enabled, Func<bool> cancelled) =>
        Change(enabled, Read, desired => Run(
            "Defender\\Set-MpPreference -DisableRealtimeMonitoring:" +
            (desired ? "$false" : "$true") + " -ErrorAction Stop")?.ExitCode == 0, cancelled);

    internal static DefenderSwitchResult Change(bool enabled, Func<DefenderState> read,
        Func<bool, bool> set, Func<bool> cancelled)
    {
        var before = read();
        if (cancelled()) return DefenderSwitchResult.NotVerified;
        if (before.Realtime == enabled) return DefenderSwitchResult.Verified;
        if (!before.CanSwitch) return DefenderSwitchResult.OpenWindowsSecurity;
        var accepted = set(enabled);
        var after = read();
        if (after.Realtime == enabled) return DefenderSwitchResult.Verified;
        if (!accepted || after.Realtime.HasValue) return DefenderSwitchResult.OpenWindowsSecurity;
        return DefenderSwitchResult.NotVerified;
    }

    private static (int ExitCode, string Output)? Run(string operation)
    {
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var module = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0",
            "Modules", "Defender", "Defender.psd1");
        if (!File.Exists(module)) return null;
        var script = "$ErrorActionPreference='Stop'; Import-Module -Name '" + module.Replace("'", "''") +
            "' -ErrorAction Stop; " + operation;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var result = ProcessProbe.RunWithExit(powershell, $"-NoProfile -NonInteractive -EncodedCommand {encoded}", 10_000);
        return result;
    }
}
