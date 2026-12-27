<#
.SYNOPSIS
  Plan v3 S11 VM acceptance helper (VM-1, VM-2 and read-only CLI smoke checks).
.DESCRIPTION
  RUN ONLY inside an isolated disposable Windows VM with revertible snapshots.
  Never runs on the owner's workstation: refuses unless -IAmOnDisposableVm is passed.
  Default mode performs READ-ONLY environment/CLI checks and writes logs to TestResults/v3-vm/.
  -RunOfflineBuild runs .\build.ps1 -SkipPublish (VM-1, no sandbox blacklist on the VM).
  -RunLiveTests runs dotnet test with WC_RUN_LIVE_TESTS=1 (VM-2; never on the host).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [switch]$IAmOnDisposableVm,
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
    [string]$OptiBoxExe = '',
    [switch]$RunOfflineBuild,
    [switch]$RunLiveTests,
    [switch]$SkipCliSmoke
)

$ErrorActionPreference = 'Stop'
if (-not $IAmOnDisposableVm) {
    throw 'Refusing to run: pass -IAmOnDisposableVm ONLY inside an isolated disposable Windows VM.'
}

$outDir = Join-Path $RepoRoot 'TestResults\v3-vm'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss')
$logPath = Join-Path $outDir ("vm-checks-{0}.log" -f $stamp)
Start-Transcript -Path $logPath -Force | Out-Null

function Format-QuotedArgs {
    param([string[]]$Arguments)
    return (($Arguments | ForEach-Object {
        if ([string]::IsNullOrEmpty($_) -or $_ -match '[\s"]') {
            '"' + ($_ -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
        } else { $_ }
    }) -join ' ')
}

function Invoke-OptiBoxCli {
    param([string]$ExePath, [string[]]$CliArgs)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $ExePath
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    # OptiBox CLI dispatch requires '--cli' as the first argument (CliRunner.IsCliInvocation).
    # Use quoted Arguments string for Windows PowerShell 5.1 (.NET Framework 4.8) compatibility.
    $psi.Arguments = Format-QuotedArgs $CliArgs
    $p = [System.Diagnostics.Process]::Start($psi)
    $stdout = $p.StandardOutput.ReadToEndAsync()
    $stderr = $p.StandardError.ReadToEndAsync()
    [void]$p.WaitForExit(60000)
    if (-not $p.HasExited) { $p.Kill(); throw 'OptiBox CLI timed out' }
    $outText = $stdout.GetAwaiter().GetResult()
    $errText = $stderr.GetAwaiter().GetResult()
    $code = $p.ExitCode
    $p.Dispose()
    return [pscustomobject]@{ ExitCode = $code; StdOut = $outText; StdErr = $errText }
}

try {
    Write-Host '=== OptiBox Plan v3 VM acceptance preflight (read-only facts) ==='
    $os = Get-CimInstance Win32_OperatingSystem
    $netRuntimes = & dotnet --list-runtimes 2>$null
    $desktop10 = @($netRuntimes | Where-Object { $_ -match '^Microsoft\.WindowsDesktop\.App 10\.' })
    $restorePointsBefore = @(Get-ComputerRestorePoint -ErrorAction SilentlyContinue)
    $facts = [ordered]@{
        TimestampUtc = (Get-Date).ToUniversalTime().ToString('o')
        OsCaption = $os.Caption
        OsBuild = $os.BuildNumber
        OsVersion = $os.Version
        Is64Bit = [Environment]::Is64BitOperatingSystem
        DotNetDesktop10Present = ($desktop10.Count -gt 0)
        RestorePointsBeforeCount = $restorePointsBefore.Count
        EnvUserName = $env:USERNAME
        ComputerName = $env:COMPUTERNAME
        RepoRoot = $RepoRoot
    }
    $facts | ConvertTo-Json | Set-Content -Path (Join-Path $outDir ("preflight-{0}.json" -f $stamp)) -Encoding UTF8
    $facts.GetEnumerator() | ForEach-Object { Write-Host ("  {0}: {1}" -f $_.Key, $_.Value) }

    $drives = Get-PSDrive -PSProvider FileSystem | Select-Object Name, Free, Used
    $drives | Format-Table -AutoSize | Out-String | Write-Host

    if (-not $OptiBoxExe) {
        $candidates = @(
            (Join-Path $RepoRoot 'app\OptiBox.exe'),
            (Join-Path $RepoRoot 'src\Wc.App\bin\Release\net10.0-windows10.0.26100.0\OptiBox.exe')
        )
        foreach ($c in $candidates) { if (Test-Path -LiteralPath $c) { $OptiBoxExe = $c; break } }
    }
    Write-Host ("OptiBoxExe: {0}" -f $OptiBoxExe)

    if (-not $SkipCliSmoke) {
        if (-not (Test-Path -LiteralPath $OptiBoxExe)) {
            Write-Warning "OptiBox.exe not found at $OptiBoxExe — build first with .\build.ps1 -SkipPublish"
        } else {
            # VM-14 read-only contract check (never launches elevated agent)
            $r = Invoke-OptiBoxCli -ExePath $OptiBoxExe -CliArgs @('--cli', 'contract')
            $r.StdOut | Set-Content -Path (Join-Path $outDir ("cli-contract-{0}.json" -f $stamp)) -Encoding UTF8
            Write-Host ("contract exit={0}" -f $r.ExitCode)
            if ($r.ExitCode -eq 0) {
                $parsed = $r.StdOut | ConvertFrom-Json
                $caps = @($parsed.capabilities)
                Write-Host ("contract capabilities count = {0} (expected 45)" -f $caps.Count)
            }

            $r = Invoke-OptiBoxCli -ExePath $OptiBoxExe -CliArgs @('--cli', 'journal', 'list', '--limit', '5')
            Write-Host ("journal list exit={0} out={1}" -f $r.ExitCode, ($r.StdOut.Trim() -replace '\s+', ' '))

            $r = Invoke-OptiBoxCli -ExePath $OptiBoxExe -CliArgs @('--cli', 'repair', 'status')
            Write-Host ("repair status exit={0} out={1}" -f $r.ExitCode, ($r.StdOut.Trim() -replace '\s+', ' '))

            # VM-14: export without --yes must refuse with needs_confirmation BEFORE broker
            $drvOut = Join-Path $outDir ("drv-export-should-not-exist-{0}" -f $stamp)
            $r = Invoke-OptiBoxCli -ExePath $OptiBoxExe -CliArgs @('--cli', 'drivers', 'export', '--out', $drvOut)
            Write-Host ("drivers export without --yes exit={0} (expected 2) out={1}" -f $r.ExitCode, ($r.StdOut.Trim() -replace '\s+', ' '))

            # VM-11: journal verify of a nonexistent file must never return 0
            $r = Invoke-OptiBoxCli -ExePath $OptiBoxExe -CliArgs @('--cli', 'journal', 'verify', '--in', (Join-Path $outDir 'missing.proof.json'))
            Write-Host ("journal verify missing exit={0} (expected non-zero)" -f $r.ExitCode)
        }
    }

    if ($RunOfflineBuild) {
        Write-Host '=== VM-1: full offline build.ps1 -SkipPublish (no host sandbox) ==='
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $RepoRoot 'build.ps1') -SkipPublish
        $buildExit = $LASTEXITCODE
        Write-Host ("build.ps1 exit={0}" -f $buildExit)
        if ($buildExit -ne 0) { throw ("VM-1 offline build failed with exit code {0}" -f $buildExit) }
        Write-Host ("Expected total at Plan v3 post-S10 prep: 1162 total, 0 failed outside sandbox (10 [LiveFact] skipped unless WC_RUN_LIVE_TESTS=1). Verify exact names in fresh .trx.")
    }

    if ($RunLiveTests) {
        Write-Host '=== VM-2: LiveFact tests on snapshot #1 (WC_RUN_LIVE_TESTS=1) ==='
        $restorePointsPreLive = @(Get-ComputerRestorePoint -ErrorAction SilentlyContinue)
        $prevEnv = $env:WC_RUN_LIVE_TESTS
        try {
            $env:WC_RUN_LIVE_TESTS = '1'
            $trxLive = Join-Path $outDir ("vm2-live-{0}.trx" -f $stamp)
            & dotnet test (Join-Path $RepoRoot 'tests\Wc.Tests\Wc.Tests.csproj') -c Release --nologo --logger ("trx;LogFileName={0}" -f [IO.Path]::GetFileName($trxLive)) --results-directory $outDir
            $liveExit = $LASTEXITCODE
            Write-Host ("dotnet test live exit={0}" -f $liveExit)
            if ($liveExit -ne 0) { Write-Warning ("VM-2 live tests reported failures (exit {0}); inspect {1}" -f $liveExit, $trxLive) }
        } finally {
            $env:WC_RUN_LIVE_TESTS = $prevEnv
        }
        $restorePointsPostLive = @(Get-ComputerRestorePoint -ErrorAction SilentlyContinue)
        Write-Host ("Restore points before={0}, after={1}. OptiBox never deletes restore points (DeleteRestorePoint is tombstone)." -f $restorePointsPreLive.Count, $restorePointsPostLive.Count)
    }

    Write-Host '=== Done. Keep .trx, vm-matrix.md and sanitized notes in TestResults/v3-vm/ (never commit private logs/VHDX/screenshots). ==='
} finally {
    Stop-Transcript | Out-Null
}
