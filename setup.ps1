[CmdletBinding()]
param(
    [switch]$Uninstall,
    [switch]$DesktopShortcut,
    [switch]$VerifyOnly,
    [string]$SourceExe,
    [ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$ExpectedManifestSha256,
    [ValidatePattern('^[A-Fa-f0-9]{40}$|^[A-Fa-f0-9]{64}$')][string]$ExpectedSignerThumbprint,
    [switch]$AllowDevInstall
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$releaseName = 'OptiBox-release.json'
$noticeName = 'WinGet-NOTICES.txt'
$productId = 'OptiBox'

function Get-SafePath([string]$Value) {
    if ($Value -notmatch '^[A-Za-z]:\\' -or $Value.Substring(3) -match '[:*?"<>|/]' -or
        $Value -match '(^|\\)[^\\]*[. ](\\|$)' -or $Value.Contains('\\')) {
        throw "Expected an absolute local path without aliases: $Value"
    }
    $full = [IO.Path]::GetFullPath($Value).TrimEnd('\')
    if ($full.Length -le 3) { throw 'Refusing a drive root.' }
    $cursor = $full
    while ($cursor) {
        try {
            $item = Get-Item -LiteralPath $cursor -Force -ErrorAction Stop
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing a reparse point: $cursor"
            }
        } catch [System.Management.Automation.ItemNotFoundException] {
        }
        $cursor = [IO.Path]::GetDirectoryName($cursor)
    }
    return $full
}

function Get-Digest([string]$Path) {
    $safe = Get-SafePath $Path
    if (-not (Test-Path -LiteralPath $safe -PathType Leaf)) { throw "Missing release file: $safe" }
    return (Get-FileHash -LiteralPath $safe -Algorithm SHA256).Hash
}

function Assert-Digest([string]$Path, [string]$Digest) {
    if ($Digest -notmatch '^[0-9A-Fa-f]{64}$' -or (Get-Digest $Path) -ine $Digest) {
        throw "Changed or unowned file; refusing before elevation: $Path"
    }
}

function Test-IsSelfSigned($Cert) {
    if (-not $Cert) { return $true }
    return ($Cert.Subject -ceq $Cert.Issuer)
}

function Assert-SignedFiles([string[]]$Files, [string]$RequiredThumbprint, [bool]$AllowDev) {
    foreach ($file in $Files) {
        $sig = Get-AuthenticodeSignature -LiteralPath $file
        if (-not $sig.SignerCertificate) {
            throw "Missing Authenticode signature on $file; refusing before elevation."
        }
        if ($RequiredThumbprint -and $sig.SignerCertificate.Thumbprint -ine $RequiredThumbprint) {
            throw "Signer mismatch on $file; refusing before elevation."
        }
        if ($sig.Status -eq 'HashMismatch') {
            throw "Tampered file detected ($($sig.Status)) on $file; refusing before elevation."
        }
        if (-not $AllowDev) {
            if ($sig.Status -ne 'Valid') {
                throw "Untrusted Authenticode signature on $file (status: $($sig.Status)); refusing before elevation."
            }
            if (Test-IsSelfSigned $sig.SignerCertificate) {
                throw "Self-signed development certificate on $file is not valid for public release; refusing before elevation."
            }
        }
    }
}

function Test-IsAdmin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($id)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Format-QuotedArgs([string[]]$Arguments) {
    return (($Arguments | ForEach-Object {
        if ([string]::IsNullOrEmpty($_) -or $_ -match '[\s"]') {
            '"' + ($_ -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
        } else { $_ }
    }) -join ' ')
}

if ($Uninstall) {
    $targetDir = Get-SafePath (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'OptiBox')
    $installedInstaller = Get-SafePath (Join-Path $targetDir 'install.ps1')
    $installedReceipt = Get-SafePath (Join-Path $targetDir '.optibox-install.json')
    if (-not (Test-Path -LiteralPath $installedInstaller -PathType Leaf) -or
        -not (Test-Path -LiteralPath $installedReceipt -PathType Leaf)) {
        throw 'No managed OptiBox installation found in Program Files.'
    }
    $receipt = [IO.File]::ReadAllText($installedReceipt) | ConvertFrom-Json
    Assert-Digest $installedInstaller ([string]$receipt.files.'install.ps1')
    if (-not $AllowDevInstall -or $ExpectedSignerThumbprint) {
        Assert-SignedFiles @($installedInstaller) $ExpectedSignerThumbprint ([bool]$AllowDevInstall)
    }
    if ($VerifyOnly) {
        Write-Host '[OK] Pre-elevation uninstall verification passed.' -ForegroundColor Green
        return
    }
    $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $installedInstaller, '-Uninstall')
    if (Test-IsAdmin) {
        & $psExe @argList
        if ($LASTEXITCODE -ne 0) { throw "Uninstall failed with exit code $LASTEXITCODE" }
        return
    }
    $quotedArgs = Format-QuotedArgs $argList
    $proc = Start-Process -FilePath $psExe -ArgumentList $quotedArgs -Verb RunAs -Wait -PassThru
    if ($proc.ExitCode -ne 0) { throw "Elevated uninstall failed with exit code $($proc.ExitCode)" }
    return
}

if (-not $SourceExe) {
    foreach ($candidate in @('OptiBox.exe', 'app\OptiBox.exe', 'publish\app\OptiBox.exe')) {
        $path = Join-Path $PSScriptRoot $candidate
        if (Test-Path -LiteralPath $path -PathType Leaf) { $SourceExe = $path; break }
    }
}
if (-not $SourceExe) { throw 'No published OptiBox.exe was found.' }
$SourceExe = Get-SafePath $SourceExe
$sourceDir = [IO.Path]::GetDirectoryName($SourceExe)
$installerPath = Get-SafePath (Join-Path $sourceDir 'install.ps1')
$manifestPath = Get-SafePath (Join-Path $sourceDir $releaseName)
$licensePath = Get-SafePath (Join-Path $sourceDir 'LICENSE')
$noticesPath = Get-SafePath (Join-Path $sourceDir 'THIRD_PARTY_NOTICES.txt')
$wingetPath = Get-SafePath (Join-Path $sourceDir $noticeName)
$setupInPkg = Join-Path $sourceDir 'setup.ps1'

if (-not $ExpectedManifestSha256 -and -not $ExpectedSignerThumbprint) {
    throw 'Pre-elevation trust check failed: pass -ExpectedManifestSha256 or -ExpectedSignerThumbprint from an independent channel.'
}

$manifestHash = Get-Digest $manifestPath
if ($ExpectedManifestSha256 -and $manifestHash -ine $ExpectedManifestSha256) {
    throw 'Release manifest SHA-256 mismatch; refusing before elevation.'
}
$manifest = [IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json
Assert-Digest $manifestPath $manifestHash

if ($manifest.schema -ne 1 -or $manifest.product -cne $productId -or
    $manifest.tests.passed -lt 1 -or $manifest.tests.failed -ne 0) {
    throw 'Invalid or untested release manifest; refusing before elevation.'
}

$isDevManifest = ($manifest.PSObject.Properties['developmentSignature'] -and $manifest.developmentSignature) -or
                 ($manifest.PSObject.Properties['publicRelease'] -and -not $manifest.publicRelease)
if ($isDevManifest -and -not ($AllowDevInstall -and $ExpectedManifestSha256)) {
    throw 'Test or development-signed package cannot be installed as a public release. Pass -AllowDevInstall with -ExpectedManifestSha256 in a test VM only.'
}

$requiredFiles = @{
    'OptiBox.exe' = $SourceExe
    'install.ps1' = $installerPath
    'LICENSE' = $licensePath
    'THIRD_PARTY_NOTICES.txt' = $noticesPath
    $noticeName = $wingetPath
}
if ($manifest.files.PSObject.Properties['setup.ps1']) {
    $requiredFiles['setup.ps1'] = Get-SafePath $setupInPkg
}

foreach ($name in $requiredFiles.Keys) {
    Assert-Digest $requiredFiles[$name] ([string]$manifest.files.$name)
}

$displayVersion = (Get-Item -LiteralPath $SourceExe).VersionInfo.ProductVersion
if (-not $displayVersion -or $displayVersion -cne $manifest.version) {
    throw 'Executable version mismatch; refusing before elevation.'
}

$filesToVerify = @($SourceExe, $installerPath)
if ($requiredFiles.ContainsKey('setup.ps1')) { $filesToVerify += $requiredFiles['setup.ps1'] }

if ($ExpectedSignerThumbprint) {
    if ($manifest.signer -and $manifest.signer -ine $ExpectedSignerThumbprint) {
        throw 'Manifest signer differs from expected publisher thumbprint.'
    }
    Assert-SignedFiles $filesToVerify $ExpectedSignerThumbprint $false
} elseif ($manifest.signer) {
    if ($manifest.developmentSignature -and -not ($AllowDevInstall -and $ExpectedManifestSha256)) {
        throw 'Development-signed package requires -AllowDevInstall and -ExpectedManifestSha256.'
    }
    if (-not ($AllowDevInstall -and $ExpectedManifestSha256)) {
        Assert-SignedFiles $filesToVerify ([string]$manifest.signer) $false
    } else {
        Assert-SignedFiles $filesToVerify ([string]$manifest.signer) ([bool]$manifest.developmentSignature)
    }
} elseif (-not ($AllowDevInstall -and $ExpectedManifestSha256)) {
    throw 'Unsigned package rejected before elevation.'
}

if ($VerifyOnly) {
    Write-Host "[OK] Pre-elevation package trust verified ($displayVersion, manifest $manifestHash)." -ForegroundColor Green
    return
}

$psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $installerPath, '-SourceExe', $SourceExe, '-ExpectedManifestSha256', $manifestHash)
if ($ExpectedSignerThumbprint) { $argList += @('-ExpectedSignerThumbprint', $ExpectedSignerThumbprint) }
if ($AllowDevInstall) { $argList += '-AllowDevInstall' }
if ($DesktopShortcut) { $argList += '-DesktopShortcut' }

if (Test-IsAdmin) {
    & $psExe @argList
    if ($LASTEXITCODE -ne 0) { throw "Install failed with exit code $LASTEXITCODE" }
    return
}

$quotedArgs = Format-QuotedArgs $argList
$proc = Start-Process -FilePath $psExe -ArgumentList $quotedArgs -Verb RunAs -Wait -PassThru
if ($proc.ExitCode -ne 0) { throw "Elevated install failed with exit code $($proc.ExitCode)" }
