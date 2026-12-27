# =====================================================================
# build.ps1 - OptiBox build pipeline (schema v1).
# 1. dotnet build every project
# 2. validate the catalogs with the app's own C# validator (--validate-catalogs):
#    one implementation for the build, the app and the tests; a broken rule never
#    reaches the tests, the publish or the zip
# 3. tests
# 4. publish (framework-dependent single-file) + deploy zip
# Windows PowerShell 5.1 compatible.
# =====================================================================
param(
    [switch]$SkipTests,
    [switch]$SkipPublish,
    # -Portable: self-contained, compressed single-file exes that run on any
    # Windows 10/11 x64 PC without an installed .NET runtime (USB stick use).
    [switch]$Portable,
    # -Sign: Authenticode-sign OptiBox.exe. Uses the code-signing certificate
    # 'CN=OptiBox' from Cert:\CurrentUser\My (created self-signed on first
    # use) or the one given by -SignThumbprint (e.g. a purchased certificate).
    [switch]$Sign,
    [string]$SignThumbprint = '',
    [ValidateSet('Release','Debug')][string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($PSScriptRoot)
if ($SkipTests -and -not $SkipPublish) { throw '-SkipTests requires -SkipPublish. Untested packages must not ship.' }
if ($Configuration -ne 'Release' -and -not $SkipPublish) { throw 'Only Release packages can be staged for distribution.' }
if ($SignThumbprint -and -not $Sign) { throw '-SignThumbprint requires -Sign.' }
if (-not $SkipTests -and ($env:WC_RUN_LIVE_TESTS -eq '1' -or $env:WC_RUN_SYSTEM_TESTS -eq '1')) {
    throw 'Run opt-in live tests separately in a disposable environment, not in the normal build.'
}
$version = [IO.File]::ReadAllText((Join-Path $root 'VERSION.txt')).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$') { throw 'Invalid VERSION.txt' }
$appProject = Join-Path $root 'src\Wc.App\Wc.App.csproj'
$tfm = ([xml][IO.File]::ReadAllText($appProject)).Project.PropertyGroup.TargetFramework
if ($tfm -notmatch '^net[0-9.]+-windows[0-9.]*$') { throw 'Expected a single Windows target framework.' }

function Assert-PlainDirectory([string]$Dir) {
    $item = Get-Item -LiteralPath $Dir -Force
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Expected a physical build directory: $Dir"
    }
}

# Include untracked source files. A commit alone does not identify a working
# copy. Exclude generated outputs and local pictures unrelated to the product.
function Get-SourceFingerprint {
    $inputs = @('VERSION.txt','Directory.Build.props','LICENSE','THIRD_PARTY_NOTICES.txt','build.ps1','install.ps1','setup.ps1')
    $dirs = New-Object 'System.Collections.Generic.Stack[string]'
    foreach ($sub in @('src','tests','catalog')) { $dirs.Push((Join-Path $root $sub)) }
    while ($dirs.Count -gt 0) {
        $dir = $dirs.Pop()
        Assert-PlainDirectory $dir
        foreach ($file in Get-ChildItem -LiteralPath $dir -Force) {
            if ($file.PSIsContainer -and $file.Name -in @('bin','obj','TestResults')) { continue }
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected source link: $($file.Name)" }
            if ($file.PSIsContainer) { $dirs.Push($file.FullName); continue }
            $inputs += $file.FullName.Substring($root.Length + 1)
        }
    }
    $items = [string[]]$inputs
    [Array]::Sort($items, [StringComparer]::Ordinal)
    $records = foreach ($relative in $items) {
        $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $root $relative)).Hash
        $relative.Replace('\','/') + ':' + $hash
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($records -join [char]10))
        return [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','')
    } finally { $sha.Dispose() }
}
$sourceFingerprint = Get-SourceFingerprint

# A7: the projects target net10.0-windows - fail fast with a clear message on older SDKs
$dotnetSdk = (& dotnet --version) 2>$null
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrEmpty($dotnetSdk)) { throw 'dotnet SDK not found on PATH' }
if ([int]($dotnetSdk.Split('.')[0]) -lt 10) { throw "OptiBox targets .NET 10 - found SDK $dotnetSdk. Install the .NET 10 SDK" }
Write-Host "SDK: $dotnetSdk" -ForegroundColor DarkCyan

Write-Host "OptiBox build. Root: $root" -ForegroundColor Cyan

# --- 1. build ---
$projects = @(
    (Join-Path $root 'src\Wc.Core\Wc.Core.csproj'),
    (Join-Path $root 'src\Wc.Agent\Wc.Agent.csproj'),
    (Join-Path $root 'src\Wc.App\Wc.App.csproj'),
    (Join-Path $root 'tests\Wc.Tests\Wc.Tests.csproj')
)
foreach ($p in $projects) {
    Write-Host "Building $p" -ForegroundColor DarkCyan
    & dotnet build $p -c $Configuration --nologo -v minimal -p:RestoreLockedMode=true
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $p" }
}

# --- 2. catalog validation ---
# alpha16: the rules are C# (Wc.Core.CatalogValidator), so they live in the binary and are
# covered by tests. Compiling first is the price of that; a broken catalog still fails the
# run before the tests, the publish and the zip. Validating the EMBEDDED copies as well
# catches a catalog that was edited but not embedded (or not embedded at all).
$appExe = Join-Path $root "src\Wc.App\bin\$Configuration\$tfm\OptiBox.exe"
if (-not (Test-Path -LiteralPath $appExe -PathType Leaf)) { throw "Missing expected TFM output: $appExe" }
Write-Host "Catalog validation: $appExe" -ForegroundColor DarkCyan

# WinExe requires ProcessStartInfo. Drain streams concurrently to avoid deadlock.
function Invoke-CatalogCheck([string]$Exe, [string]$Target) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $Exe
    $psi.Arguments = if ($Target) { '--validate-catalogs "' + $Target + '"' } else { '--validate-catalogs' }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [Text.Encoding]::UTF8
    $proc = [Diagnostics.Process]::Start($psi)
    try {
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit(120000)) { $proc.Kill(); throw "Catalog check timed out: $Exe" }
        $stdout = $outTask.GetAwaiter().GetResult()
        $stderr = $errTask.GetAwaiter().GetResult()
        Write-Host $stdout
        if ($stderr) { Write-Host $stderr -ForegroundColor Red }
        if ($proc.ExitCode -ne 0 -or $stdout -notmatch '(?m)^RESULT: ') { throw "Catalog validation failed: $Exe $Target" }
    } finally { $proc.Dispose() }
}

$which = Join-Path $root 'catalog'
Invoke-CatalogCheck $appExe $which
Invoke-CatalogCheck $appExe ''

# --- 3. tests ---
if (-not $SkipTests) {
    & (Join-Path $root 'tests\ReleaseSafety.Static.ps1')
    $testProject = Join-Path $root 'tests\Wc.Tests\Wc.Tests.csproj'
    $reportDir = Join-Path $root 'tests\Wc.Tests\TestResults'
    $trxName = 'release-' + [guid]::NewGuid().ToString('N') + '.trx'
    & dotnet test $testProject -c $Configuration --no-build --nologo --results-directory $reportDir --logger "trx;LogFileName=$trxName"
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
    $report = [xml][IO.File]::ReadAllText((Join-Path $reportDir $trxName))
    $counters = $report.SelectSingleNode("/*[local-name()='TestRun']/*[local-name()='ResultSummary']/*[local-name()='Counters']")
    $results = @($report.SelectNodes("/*[local-name()='TestRun']/*[local-name()='Results']/*[local-name()='UnitTestResult']"))
    $notExecuted = @($results | Where-Object { $_.outcome -eq 'NotExecuted' })
    $skippedCount = [Math]::Max([int]$counters.notExecuted, $notExecuted.Count)
    $expectedLiveSkips = @(
        'Wc.Tests.AgentBindingTests.RevertSession_RevertsTheChosenOlderSession_NotTheNewest',
        'Wc.Tests.AgentBindingTests.SetStartupEntry_IsJournaled_NoOpLeavesNoSession_RevertRestores',
        'Wc.Tests.AuditFixesTests.StartupToggleGuard_AllowsRun32TargetForExistingWow64Entry',
        'Wc.Tests.BrokerTests.Agent_ApplyAndRevert_HKCU_Live',
        'Wc.Tests.BrokerTests.Agent_FlushDns_CompletesHonest',
        'Wc.Tests.ProtectedServicesTests.SetStartup_ProtectedService_TargetingManual_IsNotBlockedByProtection',
        'Wc.Tests.ProtectedServicesTests.StartNow_ProtectedService_IsAllowed',
        'Wc.Tests.SecurityHardeningTests.InstallerScript_CopiesBinaryAndUninstallsCleanly',
        'Wc.Tests.ServiceManagerTests.SetStartup_SystemService_WhenFlagged_GoesThroughFullCycleWithRevert',
        'Wc.Tests.TaskManagerTests.SetState_FolderToggle_GoesThroughFullCycleWithRevert'
    )
    $isElevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    $expectedSkips = $expectedLiveSkips
    if ($isElevated) {
        # Matches [NonElevatedFact] (NativeProcess.IsElevated): on elevated hosts (e.g. GitHub Actions
        # windows-latest) real-agent tests cannot satisfy same-exe caller binding, and Display-mode
        # JournalIntegrityTests are meaningful only when non-elevated.
        $expectedNonElevatedSkips = @(
            'Wc.Tests.AgentBindingTests.RunJobs_OverRealAgent_SucceedsWithEchoVerification',
            'Wc.Tests.AuditFixesTests.Agent_SetStartupEntry_RefusesArbitraryRegistryPath',
            'Wc.Tests.AuditFixesTests.Agent_TamperedJobsFile_RefusesWholeBatch',
            'Wc.Tests.BrokerTests.Agent_HandshakeAndPlan_Works',
            'Wc.Tests.BrokerTests.Agent_ListBloatware_ReturnsInstalledWithoutProtected',
            'Wc.Tests.BrokerTests.Agent_MultiJobSession_SharesScanState',
            'Wc.Tests.BrokerTests.Agent_RefusesUnknownCapability',
            'Wc.Tests.JournalIntegrityTests.Machine_NonElevated_IsDisplay',
            'Wc.Tests.JournalIntegrityTests.Machine_NonElevated_IsDisplay_NotProduction',
            'Wc.Tests.SecurityHardeningTests.BrokerJobRunner_UsesNamedPipe_WithoutCreatingTempSessionDirs'
        )
        $expectedSkips = $expectedLiveSkips + $expectedNonElevatedSkips
    }
    $unexpectedSkips = @($notExecuted | ForEach-Object { $_.testName } | Where-Object { $_ -notin $expectedSkips })
    if (-not $counters -or [int]$counters.passed -lt 1 -or [int]$counters.failed -ne 0 -or
        [int]$counters.error -ne 0 -or [int]$counters.executed -ne [int]$counters.passed -or
        ([int]$counters.executed + $skippedCount) -ne [int]$counters.total -or
        $unexpectedSkips.Count -gt 0) {
        throw "Missing, empty or unsuccessful test report (unexpected skips: $($unexpectedSkips -join ', '))."
    }
    $testCounts = [ordered]@{
        passed = [int]$counters.passed; failed = [int]$counters.failed; skipped = $skippedCount
    }
}

# --- 4. stage, sign, validate, verify ZIP, then replace outputs ---
function Assert-DeploymentFiles([string]$Dir, [string[]]$Names) {
    Assert-PlainDirectory $Dir
    foreach ($entry in Get-ChildItem -LiteralPath $Dir -Force) {
        if ($entry.PSIsContainer -or $entry.Name -notin $Names -or
            ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected build output; inspect before publishing: $($entry.Name)"
        }
    }
}

# Windows PowerShell 5.1 Compress-Archive opens every input exclusively.
# Permit other readers, never writers. Retry only Windows sharing/lock violations.
function Open-PackageInput([string]$Path, [int]$Retries = 40) {
    for ($attempt = 0; ; $attempt++) {
        try {
            return [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        } catch [IO.IOException] {
            $code = $_.Exception.GetBaseException().HResult -band 0xffff
            if ($code -notin @(32, 33) -or $attempt -ge $Retries) { throw }
            Start-Sleep -Milliseconds 250
        }
    }
}

function Get-PackageDigest([string]$Path) {
    $stream = Open-PackageInput $Path
    try { return (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
    finally { $stream.Dispose() }
}

function New-DeploymentZip([string]$ZipFile, [string]$SourceDir, [string[]]$Names) {
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::Open($ZipFile, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $Names) {
            $source = Open-PackageInput (Join-Path $SourceDir $name)
            try {
                $target = $zip.CreateEntry($name).Open()
                try { $source.CopyTo($target) } finally { $target.Dispose() }
            } finally { $source.Dispose() }
        }
    } finally { $zip.Dispose() }
}

function Assert-Package([string]$ZipFile, [hashtable]$Expected) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($ZipFile)
    try {
        $seen = @{}
        foreach ($item in $zip.Entries) {
            $key = $item.FullName
            if ($seen.ContainsKey($key) -or -not $Expected.ContainsKey($key)) { throw "Unexpected ZIP entry: $key" }
            $seen[$key] = $true
            $s = $item.Open()
            try { $actual = (Get-FileHash -InputStream $s -Algorithm SHA256).Hash } finally { $s.Dispose() }
            if ($actual -ne $Expected[$key]) { throw "ZIP hash mismatch: $key" }
        }
        if ($seen.Count -ne $Expected.Count) { throw 'The ZIP omits a release file.' }
    } finally { $zip.Dispose() }
}

if (-not $SkipTests) {
    & (Join-Path $root 'tests\BuildPackaging.Tests.ps1')
}

if (-not $SkipPublish) {
    $flavor = if ($Portable) { 'portable' } else { 'deploy' }
    $dist = Join-Path $root 'dist'
    $finalApp = Join-Path $root 'app'
    $names = @('OptiBox.exe','install.ps1','setup.ps1','LICENSE','THIRD_PARTY_NOTICES.txt','WinGet-NOTICES.txt')
    $allNames = $names + @('OptiBox-publisher.cer','OptiBox-release.json')
    if (-not (Test-Path -LiteralPath $dist)) { [void](New-Item -ItemType Directory -Path $dist) }
    Assert-PlainDirectory $dist
    $stage = Join-Path $dist ('.stage-' + [guid]::NewGuid().ToString('N'))
    [void](New-Item -ItemType Directory -Path $stage)
    $appOut = Join-Path $stage 'app'

    # NuGet resolves this relative filename per project. Single-file/RID restore
    # adds ILLink and win-x64 targets that do not belong in the normal lock files.
    $publishArgs = @('-c', $Configuration, '-r', 'win-x64', '-p:PublishSingleFile=true', '-p:DebugType=none',
        '-p:NuGetLockFilePath=packages.publish.lock.json', '-p:RestoreLockedMode=true')
    if ($Portable) {
        $publishArgs += @('--self-contained', 'true', '-p:EnableCompressionInSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true')
    } else {
        $publishArgs += @('--self-contained', 'false')
    }

    # ONE exe: UI (asInvoker) and, when started elevated with --agent, the broker's
    # helper. Wc.Agent.csproj is a dev/test shim and is not shipped.
    Write-Host 'Publishing OptiBox.exe (UI + elevated agent mode)...' -ForegroundColor DarkCyan
    & dotnet publish (Join-Path $root 'src\Wc.App\Wc.App.csproj') @publishArgs -o $appOut
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed: Wc.App' }
    Copy-Item -LiteralPath (Join-Path $root 'install.ps1') -Destination (Join-Path $appOut 'install.ps1')
    Copy-Item -LiteralPath (Join-Path $root 'setup.ps1') -Destination (Join-Path $appOut 'setup.ps1')
    Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $appOut 'LICENSE')
    Copy-Item -LiteralPath (Join-Path $root 'THIRD_PARTY_NOTICES.txt') -Destination (Join-Path $appOut 'THIRD_PARTY_NOTICES.txt')
    $exe = Join-Path $appOut 'OptiBox.exe'
    $signer = ''
    $isDevCert = $false
    $hasPublicTrust = $false
    if ($Sign) {
        $exe = Join-Path $appOut 'OptiBox.exe'
        $subject = 'CN=OptiBox'
        if ($SignThumbprint) {
            $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Where-Object Thumbprint -eq $SignThumbprint | Select-Object -First 1
            if (-not $cert) { throw "Code-signing certificate $SignThumbprint not found in Cert:\CurrentUser\My" }
        } else {
            $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Where-Object { $_.Subject -eq $subject -and $_.NotAfter -gt (Get-Date) } |
                Sort-Object NotAfter -Descending | Select-Object -First 1
            if (-not $cert) {
                Write-Host "Creating self-signed code-signing certificate '$subject' (CurrentUser\My, private key not exportable)..." -ForegroundColor DarkCyan
                $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject $subject -CertStoreLocation Cert:\CurrentUser\My `
                    -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(5)
            }
        }
        $isSelfSigned = ($cert.Subject -ceq $cert.Issuer)
        $isDevCert = [bool](-not $SignThumbprint -or $isSelfSigned)
        $stagedInstaller = Join-Path $appOut 'install.ps1'
        $stagedSetup = Join-Path $appOut 'setup.ps1'
        $allValid = $true
        foreach ($targetToSign in @($exe, $stagedInstaller, $stagedSetup)) {
            $sig = $null
            try {
                $sig = Set-AuthenticodeSignature -FilePath $targetToSign -Certificate $cert -HashAlgorithm SHA256 -TimestampServer 'http://timestamp.digicert.com'
            } catch { $sig = $null }
            if (-not $sig -or -not $sig.SignerCertificate) {
                Write-Host "Timestamp server unreachable for $targetToSign - signing without timestamp (signature expires with the certificate)." -ForegroundColor Yellow
                $sig = Set-AuthenticodeSignature -FilePath $targetToSign -Certificate $cert -HashAlgorithm SHA256
            }
            if (-not $sig.SignerCertificate) { throw "Signing failed for ${targetToSign}: $($sig.StatusMessage)" }
            if ($sig.SignerCertificate.Thumbprint -ne $cert.Thumbprint -or ($SignThumbprint -and -not $isSelfSigned -and $sig.Status -ne 'Valid')) {
                throw "Signer differs from requested certificate or production trust check failed for $targetToSign."
            }
            if ($sig.Status -ne 'Valid') { $allValid = $false }
        }
        $signer = $cert.Thumbprint
        $hasPublicTrust = [bool](-not $isDevCert -and $allValid)
        # Public information only. The installer never imports a certificate.
        Export-Certificate -Cert $cert -FilePath (Join-Path $appOut 'OptiBox-publisher.cer') | Out-Null
        $names += 'OptiBox-publisher.cer'
        Write-Host "Signature status: $($sig.Status) (publicTrust=$hasPublicTrust, devCert=$isDevCert)" -ForegroundColor DarkCyan
    }
    $zipName = if ($hasPublicTrust) { "OptiBox-$version-$flavor.zip" } else { "OptiBox-$version-$flavor-TEST.zip" }
    $finalZip = Join-Path $dist $zipName
    $zipPath = Join-Path $stage $zipName
    if (-not $hasPublicTrust) {
        Write-Host "[TEST ARTIFACT] No trusted public Authenticode signature; artifact is marked as TEST ($zipName) and must NOT be published." -ForegroundColor Yellow
    }

    Assert-DeploymentFiles $appOut $names
    if ((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -cne $version) { throw 'Published version mismatch.' }
    Invoke-CatalogCheck $exe $which
    Invoke-CatalogCheck $exe ''
    if ((Get-SourceFingerprint) -ne $sourceFingerprint) { throw 'Inputs changed during build. Start a fresh build.' }
    $hashes = @{}
    foreach ($name in $names) { $hashes[$name] = Get-PackageDigest (Join-Path $appOut $name) }
    $manifest = [ordered]@{
        schema = 1; product = 'OptiBox'; version = $version; sdk = $dotnetSdk; tfm = $tfm
        configuration = $Configuration; flavor = $flavor; rid = 'win-x64'; sourceSha256 = $sourceFingerprint
        tests = $testCounts; signer = $signer; developmentSignature = $isDevCert
        publicRelease = $hasPublicTrust; releaseChannel = if ($hasPublicTrust) { 'release' } else { 'test' }
        files = $hashes
    }
    $manifestName = 'OptiBox-release.json'
    $manifestPath = Join-Path $appOut $manifestName
    [IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($true))
    $hashes[$manifestName] = Get-PackageDigest $manifestPath
    New-DeploymentZip $zipPath $appOut ($names + @($manifestName))
    Assert-Package $zipPath $hashes
    $zipDigest = Get-PackageDigest $zipPath

    # The installable tree and archive are both valid before either goes live.
    # Never recursively clear app\. Keep any previous pair under dist for rollback.
    $previous = Join-Path $dist ('previous-' + [guid]::NewGuid().ToString('N'))
    $oldApp = Join-Path $previous 'app'
    $oldZip = Join-Path $previous $zipName
    $lockPath = Join-Path $dist '.optibox-publish.lock'
    $lock = [IO.File]::Open($lockPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    $savedApp = $savedZip = $installedApp = $false
    try {
        if (Test-Path -LiteralPath $finalApp) { Assert-DeploymentFiles $finalApp $allNames }
        if (Test-Path -LiteralPath $finalZip) {
            $existing = Get-Item -LiteralPath $finalZip -Force
            if ($existing.PSIsContainer -or ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Unexpected destination ZIP type.'
            }
        }
        if ((Test-Path -LiteralPath $finalApp) -or (Test-Path -LiteralPath $finalZip)) {
            [void](New-Item -ItemType Directory -Path $previous)
        }
        if (Test-Path -LiteralPath $finalApp) {
            [IO.Directory]::Move($finalApp, $oldApp)
            $savedApp = $true
        }
        if (Test-Path -LiteralPath $finalZip) {
            [IO.File]::Move($finalZip, $oldZip)
            $savedZip = $true
        }
        [IO.Directory]::Move($appOut, $finalApp)
        $installedApp = $true
        [IO.File]::Move($zipPath, $finalZip)
    } catch {
        Write-Warning "Promotion failed. Check staged/previous outputs in $dist"
        if ($installedApp) { [IO.Directory]::Move($finalApp, $appOut) }
        if ($savedZip) { [IO.File]::Move($oldZip, $finalZip) }
        if ($savedApp) { [IO.Directory]::Move($oldApp, $finalApp) }
        throw
    } finally {
        $lock.Dispose()
        [IO.File]::Delete($lockPath)
    }
    [IO.Directory]::Delete($stage, $false)
    if ($savedApp -or $savedZip) { Write-Host "Previous output retained: $previous" }
    Write-Host "Manifest SHA256: $($hashes[$manifestName])"
    Write-Host "[OK] $finalZip SHA256: $zipDigest" -ForegroundColor Green
}

Write-Host '[OK] OptiBox build complete.' -ForegroundColor Green
