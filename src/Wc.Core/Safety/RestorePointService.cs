using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Wc.Core.Safety;

/// <summary>Contract for the H-3 safety gates: the ApplyEngine requires a restore point
/// before any mutation and never accepts "we tried" as success. Injectable for tests.</summary>
public interface IRestorePointProvider
{
    RestorePointService.Outcome Create(string description);

    /// <summary>Creation time (UTC) of the newest existing restore point, null when
    /// none exists or it cannot be determined (service broken, no access).</summary>
    DateTime? GetNewestPointUtc();

    // ---- round-3 item 12: restore-point rotation ----

    /// <summary>All existing points, newest first. ShadowId may be null when the matching
    /// VSS shadow cannot be identified (such points are never deleted by the rotation).</summary>
    IReadOnlyList<RestorePointInfo> ListPoints();

    /// <summary>Deletes the VSS shadow behind one restore point. Throws on failure.</summary>
    void DeleteShadow(string shadowId);

    /// <summary>The configured SystemRestorePointCreationFrequency in minutes, null when
    /// the value is absent (Windows default: 1440).</summary>
    int? ReadCreationFrequency();

    /// <summary>Sets the creation-frequency limit; null removes the value (default 1440).</summary>
    void WriteCreationFrequency(int? minutes);
}

/// <summary>One restore point for the rotation logic (item 12).</summary>
public sealed record RestorePointInfo(int SequenceNumber, DateTime CreatedUtc, string? ShadowId,
    string? Description = null);

/// <summary>
/// System restore point as a service. Ports the proven child-process pattern from
/// WinControl 2.x Core.ps1 New-WcSafetyPoint (D11 fix): Checkpoint-Computer goes through
/// WMI/COM and dies with RPC_E_WRONG_THREAD on a WinForms UI thread, so the whole
/// operation runs in a separate PowerShell process. Success is claimed only when a NEW
/// restore point is verified (sequence number grew) - the D4 honesty rule.
/// Exit codes: 0 created, 4 created (unverified), 2 refused by Windows (e.g. the
/// 1440-minute limit), 3 error. The helper is bounded by a hard timeout (audit M-3).
/// </summary>
public sealed class RestorePointService : IRestorePointProvider
{
    public enum PointResult { Created, CreatedUnverified, Refused, Error }

    public sealed record Outcome(PointResult Result, string Detail);

    // item 12: with the frequency limit lifted the creation REALLY runs for the first
    // time - a shadow copy creation on slow storage can exceed 2 minutes
    private const int HelperTimeoutMs = 240_000;

    private static string PowerShellExe =>
        Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    public Outcome Create(string description)
    {
        // Plain raw string + environment variables: no string interpolation into PS syntax.
        // Results go straight to UTF-8 stdout (zero %TEMP% files to race/symlink).
        var child = """
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
            try {
                $before = @(Get-ComputerRestorePoint -ErrorAction Stop)
            } catch {
                Write-Output 'UNVERIFIED'
                exit 4
            }
            $max = 0
            foreach ($p in $before) { $max = [Math]::Max($max, [int]$p.SequenceNumber) }
            try {
                Checkpoint-Computer -Description $env:WC_DESC -RestorePointType 'MODIFY_SETTINGS' -ErrorAction Stop
            } catch {
                Write-Output ('ERR ' + $_.Exception.Message)
                exit 3
            }
            try {
                $verified = @(Get-ComputerRestorePoint -ErrorAction Stop | Where-Object {
                    $_.SequenceNumber -gt $max -and $_.Description -ceq $env:WC_DESC
                })
                if ($verified.Count -gt 0) { Write-Output 'CREATED'; exit 0 }
            } catch {
                Write-Output 'UNVERIFIED'
                exit 4
            }
            Write-Output 'REFUSED'
            exit 2
            """;

        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(child));
        var (exitCode, status) = RunHelper(encoded, new Dictionary<string, string> { ["WC_DESC"] = description });
        if (exitCode is null)
            return new Outcome(PointResult.Error, $"helper did not finish within {HelperTimeoutMs / 1000} s");
        var lastLine = LastLine(status);
        return Classify(exitCode.Value, lastLine);
    }

    /// <summary>List System Restore points without guessing their relation to VSS.</summary>
    public IReadOnlyList<RestorePointInfo> ListPoints()
    {
        var child = """
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
            $out = @()
            $errs = @()
            try {
                Get-ComputerRestorePoint -ErrorAction Stop | ForEach-Object {
                    $t = [System.Management.ManagementDateTimeConverter]::ToDateTime($_.CreationTime)
                    $out += ('P|' + $_.SequenceNumber + '|' + $t.ToUniversalTime().ToString('o') + '||' + (('' + $_.Description) -replace '[\r\n|]', ' '))
                }
            } catch { $errs += ('ERR|' + $_.Exception.Message) }
            @($out + $errs) | ForEach-Object { Write-Output $_ }
            """;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(child));
        var (exitCode, status) = RunHelper(encoded);
        var (result, error) = ParseHelperOutput(status);
        if (exitCode is not 0 || error is not null)
            throw new InvalidOperationException(Loc.Tr("список точек не читается: ") + (error ?? "helper did not complete"));
        return result.OrderByDescending(p => p.CreatedUtc).ToList();
    }

    /// <summary>Section 8: parse the helper's line protocol (P|seq|utc|shadowId|description,
    /// ERR|text). Extracted for tests: a WMI failure must surface as an error, never as a
    /// clean "0 points" - that lie hid the ListPoints bug for two releases.</summary>
    internal static (List<RestorePointInfo> Points, string? Error) ParseHelperOutput(string? content)
    {
        var result = new List<RestorePointInfo>();
        string? error = null;
        if (content is null) return (result, error);
        foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split('|');
            if (parts.Length >= 2 && parts[0] == "ERR")
            {
                error ??= string.Join('|', parts[1..]);
                continue;
            }
            if (parts.Length >= 4 && parts[0] == "P" &&
                int.TryParse(parts[1], out var seq))
                result.Add(new RestorePointInfo(seq,
                    DateTime.Parse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    string.IsNullOrWhiteSpace(parts[3]) ? null : parts[3],
                    parts.Length > 4 && !string.IsNullOrWhiteSpace(parts[4]) ? parts[4].Trim() : null));
        }
        return (result, error);
    }

    // Legacy provider hooks are disabled; a point description does not prove ownership.
    public void DeleteShadow(string shadowId) =>
        throw new NotSupportedException("OptiBox does not delete restore points.");

    public int? ReadCreationFrequency() =>
        throw new NotSupportedException("OptiBox does not access restore frequency policy.");

    public void WriteCreationFrequency(int? minutes) =>
        throw new NotSupportedException("OptiBox does not change restore frequency policy.");

    /// <summary>H-3 fresh-point check: when Windows refuses a NEW point (24 h limit or
    /// policy) the gate still passes if a recent point actually exists - the protection
    /// goal "a restore point exists" is already satisfied.</summary>
    public DateTime? GetNewestPointUtc()
    {
        var child = """
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
            try {
                $p = Get-ComputerRestorePoint -ErrorAction Stop | Sort-Object -Property SequenceNumber | Select-Object -Last 1
                if ($p) {
                    $t = [System.Management.ManagementDateTimeConverter]::ToDateTime($p.CreationTime)
                    Write-Output ('OK ' + $t.ToUniversalTime().ToString('o'))
                    exit 0
                }
            } catch {
                Write-Output ('ERR ' + $_.Exception.Message)
            }
            exit 2
            """;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(child));
        var (exitCode, status) = RunHelper(encoded);
        return ParseNewestPoint(exitCode, LastLine(status));
    }

    // Only accept the helper's exact UTC round-trip receipt. An unspecified/local
    // timestamp must not be compared as if it were UTC at the 24-hour safety gate.
    internal static DateTime? ParseNewestPoint(int? exitCode, string? line)
    {
        if (exitCode is not 0 || line is null || !line.StartsWith("OK ", StringComparison.Ordinal))
            return null;
        return DateTime.TryParseExact(line.AsSpan(3), "O", CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var utc) && utc.Kind == DateTimeKind.Utc ? utc : null;
    }

    /// <summary>Runs the PowerShell helper with async stdout/stderr drain (no temp files,
    /// no pipe buffer deadlock, hard timeout with process tree kill).</summary>
    private static (int? ExitCode, string? Output) RunHelper(string encodedCommand,
        IReadOnlyDictionary<string, string>? env = null)
    {
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = PowerShellExe,
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encodedCommand}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (env is not null)
            foreach (var (k, v) in env) proc.StartInfo.Environment[k] = v;

        const int maxChars = 512 * 1024;
        var stdout = new StringBuilder();
        var outDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool truncated = false;

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) { outDone.TrySetResult(); return; }
            if (truncated || e.Data.Length > maxChars - stdout.Length - Environment.NewLine.Length)
                truncated = true;
            else
                stdout.AppendLine(e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) errDone.TrySetResult();
        };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        if (!proc.WaitForExit(HelperTimeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return (null, null);
        }
        // No partial transcript may authorize a change. The completion sources can
        // also safely receive a late EOF after timeout and disposal of the process.
        if (!Task.WhenAll(outDone.Task, errDone.Task).Wait(2000) || truncated)
            return (-1, "ERR incomplete restore helper output");
        var text = stdout.ToString().Trim();
        return (proc.ExitCode, text.Length == 0 ? null : text);
    }

    private static string? LastLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var raw in text.Split('\n').Reverse())
        {
            var t = raw.Trim();
            if (t.Length > 0) return t;
        }
        return null;
    }

    // Exiting normally is not evidence that a new checkpoint was verified.
    internal static Outcome Classify(int exitCode, string? status) => (exitCode, status) switch
    {
        (0, "CREATED") => new Outcome(PointResult.Created, "restore point created and verified"),
        (4, "UNVERIFIED") => new Outcome(PointResult.CreatedUnverified, "restore point creation could not be verified"),
        (2, "REFUSED") => new Outcome(PointResult.Refused, "Windows refused (e.g. the 1440-minute limit or policy)"),
        (0 or 2 or 4, _) => new Outcome(PointResult.Error, "missing or inconsistent restore helper receipt"),
        _ => new Outcome(PointResult.Error, status is not null && status.StartsWith("ERR ", StringComparison.Ordinal)
            ? status[4..]
            : $"helper process exit code {exitCode}"),
    };
}
