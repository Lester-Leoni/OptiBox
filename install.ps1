[CmdletBinding()]
param(
    [switch]$Uninstall,
    [switch]$DesktopShortcut,
    [string]$TargetDir = (Join-Path $env:ProgramFiles 'OptiBox'),
    [string]$SourceExe,
    [switch]$PurgeData,
    [switch]$SkipAcl,
    [switch]$NoShortcuts,
    [switch]$NoRegistry,
    [string]$StartMenuDir,
    # Optional pin obtained independently of the download. The release manifest alone
    # detects corruption, not a malicious replacement of the whole distribution.
    [ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$ExpectedManifestSha256,
    # Optional publisher certificate thumbprint obtained independently of the download.
    [ValidatePattern('^[A-Fa-f0-9]{40}$|^[A-Fa-f0-9]{64}$')][string]$ExpectedSignerThumbprint,
    # Explicit opt-in for unsigned or self-signed test builds (still requires -ExpectedManifestSha256).
    [switch]$AllowDevInstall,
    # Verify manifest hashes and Authenticode signatures without elevating or installing.
    [switch]$VerifyOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$receiptName = '.optibox-install.json'
$releaseName = 'OptiBox-release.json'
$productId = 'OptiBox'
$noticeName = 'WinGet-NOTICES.txt'
$shortcutName = 'OptiBox.lnk'

function Test-DotNet10DesktopRuntime {
    $candidates = @(
        (Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App'),
        (Join-Path $env:ProgramFiles 'dotnet\x64\shared\Microsoft.WindowsDesktop.App')
    )
    if ($env:DOTNET_ROOT_X64) { $candidates += (Join-Path $env:DOTNET_ROOT_X64 'shared\Microsoft.WindowsDesktop.App') }
    foreach ($root in $candidates) {
        if (-not $root -or -not (Test-Path -LiteralPath $root -PathType Container)) { continue }
        foreach ($dir in @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue)) {
            if ($dir.Name -match '^10\.\d+\.\d+' -and
                (Test-Path -LiteralPath (Join-Path $dir.FullName 'System.Windows.Forms.dll') -PathType Leaf) -and
                (Test-Path -LiteralPath (Join-Path $dir.FullName 'WindowsBase.dll') -PathType Leaf)) {
                return $true
            }
        }
    }
    return $false
}

function Test-IsAdmin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($id)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

# Never take a filesystem destination from a receipt. Reject aliases and check
# the complete existing chain, not just the leaf, before reading or writing.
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
            # A missing destination is expected. Existing ancestors are still checked.
        }
        $cursor = [IO.Path]::GetDirectoryName($cursor)
    }
    return $full
}

function Assert-InstallScope([string]$Target, [string]$MachineTarget, [string]$TempRoot,
                             [bool]$Sandbox, [bool]$Elevated) {
    if ($Sandbox) {
        if ($Elevated -or -not $Target.StartsWith($TempRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Sandbox installs require a non-elevated, dedicated subdirectory of TEMP.'
        }
    } elseif (-not $Elevated -or $Target -ine $MachineTarget) {
        throw 'Run as Administrator with the default Program Files\OptiBox destination.'
    }
}

function Get-Digest([string]$Path) {
    $safe = Get-SafePath $Path
    if (-not (Test-Path -LiteralPath $safe -PathType Leaf)) { throw "Missing release file: $safe" }
    return (Get-FileHash -LiteralPath $safe -Algorithm SHA256).Hash
}

function Assert-Digest([string]$Path, [string]$Digest) {
    if ($Digest -notmatch '^[0-9A-Fa-f]{64}$' -or (Get-Digest $Path) -ine $Digest) {
        throw "Changed or unowned file; refusing to continue: $Path"
    }
}

function Assert-Receipt($Receipt, [string]$Target, [string]$Scope) {
    if ($Receipt.product -cne 'OptiBox' -or $Receipt.schema -ne 1 -or
        $Receipt.target -ine $Target -or $Receipt.scope -cne $Scope -or
        $Receipt.id -notmatch '^[0-9A-Fa-f]{32}$' -or $Receipt.registry -isnot [bool] -or
        ($Scope -eq 'sandbox' -and ($Receipt.registry -or $Receipt.desktopHash))) {
        throw 'Invalid OptiBox installation receipt. No ownership inferred from directory name.'
    }
}

function Assert-ProtectedDirectory([string]$Path) {
    $acl = Get-Acl -LiteralPath $Path
    $sid = [Security.Principal.SecurityIdentifier]
    $trusted = @('S-1-5-18', 'S-1-5-32-544')
    if ($acl.GetOwner($sid).Value -notin $trusted -or -not $acl.AreAccessRulesProtected) {
        throw 'Existing installation directory ownership or inherited permissions have changed.'
    }
    $dangerous = [Security.AccessControl.FileSystemRights]'Write, Delete, DeleteSubdirectoriesAndFiles, ChangePermissions, TakeOwnership'
    foreach ($rule in $acl.GetAccessRules($true, $true, $sid)) {
        if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin $trusted -and
            (($rule.FileSystemRights -band $dangerous) -or ([int64]$rule.FileSystemRights -band 0x50000000))) {
            throw 'Existing installation directory is writable by a non-administrator.'
        }
    }
}

function Set-AdminOnlyDirectoryAcl([string]$DirPath) {
    $adminsSid = New-Object Security.Principal.SecurityIdentifier([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
    $systemSid = New-Object Security.Principal.SecurityIdentifier([Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
    $usersSid  = New-Object Security.Principal.SecurityIdentifier([Security.Principal.WellKnownSidType]::BuiltinUsersSid, $null)

    $inherit = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit
    $prop = [Security.AccessControl.PropagationFlags]::None

    $sec = New-Object Security.AccessControl.DirectorySecurity
    $sec.SetOwner($adminsSid)
    $sec.SetAccessRuleProtection($true, $false)
    $sec.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($systemSid, [Security.AccessControl.FileSystemRights]::FullControl, $inherit, $prop, [Security.AccessControl.AccessControlType]::Allow)))
    $sec.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($adminsSid, [Security.AccessControl.FileSystemRights]::FullControl, $inherit, $prop, [Security.AccessControl.AccessControlType]::Allow)))
    $sec.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($usersSid,  [Security.AccessControl.FileSystemRights]::ReadAndExecute, $inherit, $prop, [Security.AccessControl.AccessControlType]::Allow)))
    Set-Acl -LiteralPath $DirPath -AclObject $sec
}

function Set-AdminOnlyFileAcl([string]$FilePath) {
    $adminsSid = New-Object Security.Principal.SecurityIdentifier([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
    $systemSid = New-Object Security.Principal.SecurityIdentifier([Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
    $usersSid  = New-Object Security.Principal.SecurityIdentifier([Security.Principal.WellKnownSidType]::BuiltinUsersSid, $null)

    $sec = New-Object Security.AccessControl.FileSecurity
    $sec.SetOwner($adminsSid)
    $sec.SetAccessRuleProtection($true, $false)
    $sec.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($systemSid, [Security.AccessControl.FileSystemRights]::FullControl, [Security.AccessControl.AccessControlType]::Allow)))
    $sec.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($adminsSid, [Security.AccessControl.FileSystemRights]::FullControl, [Security.AccessControl.AccessControlType]::Allow)))
    $sec.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($usersSid,  [Security.AccessControl.FileSystemRights]::ReadAndExecute, [Security.AccessControl.AccessControlType]::Allow)))
    Set-Acl -LiteralPath $FilePath -AclObject $sec
}

function Assert-Shortcut([string]$Path, [string]$ExpectedHash, [string]$Target) {
    if (-not $ExpectedHash) {
        if (Test-Path -LiteralPath $Path) { throw "Refusing to replace an unowned shortcut: $Path" }
        return
    }
    Assert-Digest $Path $ExpectedHash
    $shell = New-Object -ComObject WScript.Shell
    if ($shell.CreateShortcut($Path).TargetPath -ine $Target) { throw "Shortcut target changed: $Path" }
}

function New-Shortcut([string]$Path, [string]$Target) {
    $parent = Get-SafePath ([IO.Path]::GetDirectoryName($Path))
    [void][IO.Directory]::CreateDirectory($parent)
    Assert-Shortcut $Path '' $Target
    $shell = New-Object -ComObject WScript.Shell
    $link = $shell.CreateShortcut($Path)
    $link.TargetPath = $Target
    $link.WorkingDirectory = [IO.Path]::GetDirectoryName($Target)
    $link.Description = 'OptiBox'
    $link.Save()
    return Get-Digest $Path
}

function Get-InstallFileNames([string]$Scope) {
    # Fixed allowlist. Extra receipt keys must never become filesystem operations.
    if ($Scope -eq 'machine') {
        return @('OptiBox.exe', 'install.ps1', 'setup.ps1', 'LICENSE', 'THIRD_PARTY_NOTICES.txt', 'WinGet-NOTICES.txt', 'OptiBox-release.json')
    }
    return @('OptiBox.exe', 'install.ps1')
}

function Remove-OwnedFile([string]$Path, [string]$Digest) {
    Assert-Digest $Path $Digest
    [IO.File]::Delete($Path)
}

function Remove-EmptyDirectory([string]$Path) {
    $safe = Get-SafePath $Path
    if ([IO.Directory]::GetFileSystemEntries($safe).Length -eq 0) {
        [IO.Directory]::Delete($safe, $false)
    } else {
        Write-Warning "Other files remain in $safe; they have not been deleted."
    }
}

# Machine installation is deliberately narrow; -SkipAcl is an isolated test
# fixture, not an elevated custom-path installation option.
if ($PurgeData) { throw '-PurgeData is no longer supported. Review user data separately.' }
$isAdmin = Test-IsAdmin
$scope = if ($SkipAcl) { 'sandbox' } else { 'machine' }
$fullTargetDir = Get-SafePath $TargetDir
$defaultTarget = Get-SafePath (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'OptiBox')
$tempRoot = if ($SkipAcl) { Get-SafePath ([IO.Path]::GetTempPath()) } else { '' }
if (-not $VerifyOnly) { Assert-InstallScope $fullTargetDir $defaultTarget $tempRoot ([bool]$SkipAcl) $isAdmin }
if ($SkipAcl) {
    if (-not $NoRegistry -or $DesktopShortcut -or (-not $NoShortcuts -and -not $StartMenuDir)) {
        throw 'Sandbox requires -NoRegistry and a private -StartMenuDir or -NoShortcuts; no desktop shortcut.'
    }
} elseif ($StartMenuDir) { throw 'Custom Start Menu paths are only supported in the isolated sandbox.' }

$destExe = Join-Path $fullTargetDir 'OptiBox.exe'
$destInstaller = Join-Path $fullTargetDir 'install.ps1'
$receiptPath = Join-Path $fullTargetDir $receiptName
$uninstallRegPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\OptiBox'
$ownedNames = @(Get-InstallFileNames $scope)
$receipt = $null
$installId = [guid]::NewGuid().ToString('N')
$startHash = $desktopHash = ''
$ownRegistry = $false

if (-not $VerifyOnly -and (Test-Path -LiteralPath $fullTargetDir)) {
    if (-not (Test-Path -LiteralPath $fullTargetDir -PathType Container)) { throw 'Installation path is not a directory.' }
    if (-not $SkipAcl) { Assert-ProtectedDirectory $fullTargetDir }
    $receiptPath = Get-SafePath $receiptPath
    if (-not (Test-Path -LiteralPath $receiptPath -PathType Leaf)) {
        throw 'An existing or legacy directory has no ownership receipt. Move it aside manually before installing.'
    }
    $receipt = [IO.File]::ReadAllText($receiptPath) | ConvertFrom-Json
    Assert-Receipt $receipt $fullTargetDir $scope
    $installId = $receipt.id
    foreach ($name in $ownedNames) { Assert-Digest (Join-Path $fullTargetDir $name) $receipt.files.$name }
    $startHash = [string]$receipt.startHash
    $desktopHash = [string]$receipt.desktopHash
    $ownRegistry = $receipt.registry
} elseif ($Uninstall) { throw 'No managed installation found.' }

$createStart = -not $VerifyOnly -and -not $Uninstall -and -not $NoShortcuts -and -not $startHash
$createDesktop = -not $VerifyOnly -and -not $Uninstall -and -not $NoShortcuts -and $DesktopShortcut -and -not $desktopHash
$startPath = $desktopPath = ''
if ($startHash -or $createStart) {
    if ($SkipAcl) {
        if (-not $StartMenuDir) { throw 'Provide the original sandbox StartMenuDir.' }
        $menu = Get-SafePath $StartMenuDir
        Assert-InstallScope $menu $defaultTarget $tempRoot $true $isAdmin
        if ($menu -ieq $fullTargetDir -or $menu.StartsWith($fullTargetDir + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Use a separate sandbox shortcut directory.'
        }
    } else {
        $menu = [Environment]::GetFolderPath('CommonPrograms')
        if (-not $menu) { throw 'Common Programs folder unavailable.' }
    }
    $startPath = Get-SafePath (Join-Path $menu $shortcutName)
    if ($startHash -and $receipt.startPath -ine $startPath) { throw 'Start Menu location changed.' }
    if ($startHash -and -not (Test-Path -LiteralPath $startPath)) {
        Write-Warning "Recorded Start Menu shortcut is missing; skipping deleted link: $startPath"
        $startHash = ''
        if (-not $Uninstall -and -not $NoShortcuts) { $createStart = $true }
    } else {
        Assert-Shortcut $startPath $startHash $destExe
    }
}
if ($desktopHash -or $createDesktop) {
    $desk = [Environment]::GetFolderPath('CommonDesktopDirectory')
    if (-not $desk) { throw 'Common Desktop folder unavailable.' }
    $desktopPath = Get-SafePath (Join-Path $desk $shortcutName)
    if ($desktopHash -and $receipt.desktopPath -ine $desktopPath) { throw 'Desktop location changed.' }
    if ($desktopHash -and -not (Test-Path -LiteralPath $desktopPath)) {
        Write-Warning "Recorded desktop shortcut is missing; skipping deleted link: $desktopPath"
        $desktopHash = ''
        if (-not $Uninstall -and -not $NoShortcuts -and $DesktopShortcut) { $createDesktop = $true }
    } else {
        Assert-Shortcut $desktopPath $desktopHash $destExe
    }
}

$register = -not $VerifyOnly -and ($ownRegistry -or (-not $Uninstall -and -not $NoRegistry))
if ($register) {
    if ($ownRegistry) {
        $reg = Get-ItemProperty -LiteralPath $uninstallRegPath
        if ($reg.InstallLocation -ine $fullTargetDir -or $reg.OptiBoxInstallId -ne $installId -or
            (Get-Item -LiteralPath $uninstallRegPath).SubKeyCount -ne 0) {
            throw 'Uninstall registration belongs to another installation or contains unexpected subkeys.'
        }
    } elseif (Test-Path -LiteralPath $uninstallRegPath) { throw 'Refusing to replace another uninstall registration.' }
}

if ($receipt) {
    foreach ($p in @(Get-Process -Name 'OptiBox' -ErrorAction SilentlyContinue)) {
        if ($p.Path -ieq $destExe) { throw 'Close OptiBox before updating or uninstalling it.' }
    }
}

if ($Uninstall) {
    # Remove our scheduled task BEFORE deleting the executable; never report a clean
    # uninstall while a task still points at OptiBox. If absent, no change is needed.
    $existingTasks = @()
    try { $existingTasks = @(Get-ScheduledTask -TaskName 'OptiBox Maintenance' -TaskPath '\OptiBox\' -ErrorAction SilentlyContinue) }
    catch {
        Write-Warning "Could not query scheduled task '\OptiBox\OptiBox Maintenance': $($_.Exception.Message)"
        $existingTasks = @()
    }
    if ($existingTasks.Count -gt 0) {
        Unregister-ScheduledTask -TaskName 'OptiBox Maintenance' -TaskPath '\OptiBox\' -Confirm:$false -ErrorAction Stop
        $remainingTasks = @(Get-ScheduledTask -TaskName 'OptiBox Maintenance' -TaskPath '\OptiBox\' -ErrorAction SilentlyContinue)
        if ($remainingTasks.Count -gt 0) { throw 'Scheduled maintenance task removal was not confirmed.' }
        try {
            $schedSvc = New-Object -ComObject 'Schedule.Service'
            $schedSvc.Connect()
            $schedRoot = $schedSvc.GetFolder('\')
            try { $schedRoot.DeleteFolder('OptiBox', 0) } catch { } # non-empty folder stays for its other tasks
        } catch { }
    }
    # Deliberately non-recursive. No ACL changes, process kills, certificate store
    # operations or profile purges. Never remove an unrecorded shortcut.
    if ($startHash) { Remove-OwnedFile $startPath $startHash }
    if ($desktopHash) { Remove-OwnedFile $desktopPath $desktopHash }
    if ($ownRegistry) { Remove-Item -LiteralPath $uninstallRegPath -Force }
    foreach ($name in $ownedNames) { Remove-OwnedFile (Join-Path $fullTargetDir $name) $receipt.files.$name }
    [IO.File]::Delete($receiptPath)
    Remove-EmptyDirectory $fullTargetDir
    Write-Host '[OK] OptiBox uninstalled. User data retained.' -ForegroundColor Green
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
$sources = @{ 'OptiBox.exe' = $SourceExe; 'install.ps1' = $PSCommandPath }
$expected = @{}
$displayVersion = 'sandbox'
if (-not $SkipAcl) {
    $sources[$releaseName] = Join-Path $sourceDir $releaseName
    $sources['setup.ps1'] = Join-Path $sourceDir 'setup.ps1'
    $sources['LICENSE'] = Join-Path $sourceDir 'LICENSE'
    $sources['THIRD_PARTY_NOTICES.txt'] = Join-Path $sourceDir 'THIRD_PARTY_NOTICES.txt'
    $sources[$noticeName] = Join-Path $sourceDir $noticeName
    $manifestPath = Get-SafePath $sources[$releaseName]
    $manifestHash = Get-Digest $manifestPath
    if (-not $ExpectedManifestSha256 -and -not $ExpectedSignerThumbprint) {
        throw 'Publisher trust cannot be established from the package manifest alone. Pass -ExpectedManifestSha256 or -ExpectedSignerThumbprint from an independent official channel.'
    }
    if ($ExpectedManifestSha256 -and $manifestHash -ine $ExpectedManifestSha256) { throw 'Release manifest pin mismatch.' }
    $manifest = [IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json
    Assert-Digest $manifestPath $manifestHash
    if ($manifest.schema -ne 1 -or $manifest.product -cne $productId -or
        $manifest.tests.passed -lt 1 -or $manifest.tests.failed -ne 0) { throw 'Invalid or untested release.' }
    $isDevManifest = ($manifest.PSObject.Properties['developmentSignature'] -and $manifest.developmentSignature) -or
                     ($manifest.PSObject.Properties['publicRelease'] -and -not $manifest.publicRelease)
    if ($isDevManifest -and -not ($AllowDevInstall -and $ExpectedManifestSha256)) {
        throw 'Development or test release cannot be installed without -AllowDevInstall and an independently verified -ExpectedManifestSha256.'
    }
    foreach ($name in @('OptiBox.exe', 'install.ps1', 'setup.ps1', 'LICENSE', 'THIRD_PARTY_NOTICES.txt', $noticeName)) {
        $expected[$name] = [string]$manifest.files.$name
        Assert-Digest $sources[$name] $expected[$name]
    }
    $expected[$releaseName] = $manifestHash
    $displayVersion = (Get-Item -LiteralPath $SourceExe).VersionInfo.ProductVersion
    if (-not $displayVersion -or $displayVersion -cne $manifest.version) { throw 'Executable version mismatch.' }
    $signedTargets = @($SourceExe, $PSCommandPath, (Get-SafePath $sources['setup.ps1']))
    if ($ExpectedSignerThumbprint) {
        foreach ($signedFile in $signedTargets) {
            $sig = Get-AuthenticodeSignature -LiteralPath $signedFile
            if (-not $sig.SignerCertificate -or $sig.SignerCertificate.Thumbprint -ine $ExpectedSignerThumbprint) {
                throw "Release signer mismatch for $signedFile."
            }
            if ($sig.Status -ne 'Valid') {
                throw "Untrusted Authenticode signature for $signedFile (status: $($sig.Status))."
            }
            if (-not $AllowDevInstall -and ($sig.SignerCertificate.Subject -ceq $sig.SignerCertificate.Issuer)) {
                throw "Self-signed development certificate on $signedFile cannot pass public trust check."
            }
        }
        if ($manifest.signer -and $manifest.signer -ine $ExpectedSignerThumbprint) {
            throw 'Manifest signer differs from expected publisher thumbprint.'
        }
    } elseif ($manifest.signer) {
        foreach ($signedFile in $signedTargets) {
            $sig = Get-AuthenticodeSignature -LiteralPath $signedFile
            if (-not $sig.SignerCertificate -or $sig.SignerCertificate.Thumbprint -ine $manifest.signer) {
                throw "Release signer mismatch for $signedFile."
            }
            if ($sig.Status -eq 'HashMismatch') {
                throw "Tampered signature detected on $signedFile."
            }
            $selfSigned = ($sig.SignerCertificate.Subject -ceq $sig.SignerCertificate.Issuer)
            if ($sig.Status -ne 'Valid' -or $selfSigned) {
                if (-not ($AllowDevInstall -and $manifest.developmentSignature -and $ExpectedManifestSha256)) {
                    throw 'Untrusted or development signature. Development builds require -AllowDevInstall together with an independently verified -ExpectedManifestSha256.'
                }
            }
        }
    } elseif (-not ($AllowDevInstall -and $ExpectedManifestSha256)) {
        throw 'Unsigned release manifest requires -AllowDevInstall and an independently verified -ExpectedManifestSha256.'
    }
} else {
    foreach ($name in $ownedNames) { $expected[$name] = Get-Digest $sources[$name] }
}

if ($VerifyOnly) {
    Write-Host "[OK] Package trust verified: $SourceExe ($displayVersion)" -ForegroundColor Green
    return
}

# Framework-dependent packages fail fast BEFORE staging when .NET 10 Desktop Runtime (x64) is absent.
if ($scope -eq 'machine' -and -not $VerifyOnly -and -not (Test-DotNet10DesktopRuntime)) {
    throw 'This package requires .NET 10 Desktop Runtime (x64). Install it first or use a self-contained (-Portable) build.'
}

# Stage in a new sibling and verify every copied byte before modifying the
# installation. Never overwrite through an existing file or an arbitrary link.
$stage = Get-SafePath (Join-Path ([IO.Path]::GetDirectoryName($fullTargetDir)) ('.optibox-install-' + [guid]::NewGuid().ToString('N')))
[void](New-Item -ItemType Directory -Path $stage)
$published = @()
$backups = @()
$createdTarget = $createdRegistry = $changedVersion = $false
try {
    if (-not $SkipAcl) { Set-AdminOnlyDirectoryAcl $stage }
    foreach ($name in $ownedNames) {
        $staged = Join-Path $stage $name
        [IO.File]::Copy($sources[$name], $staged, $false)
        Assert-Digest $staged $expected[$name]
        if (-not $SkipAcl) { Set-AdminOnlyFileAcl $staged }
    }
    if (-not $receipt) {
        [void](New-Item -ItemType Directory -Path $fullTargetDir)
        $createdTarget = $true
        if (-not $SkipAcl) { Set-AdminOnlyDirectoryAcl $fullTargetDir }
    }
    [void](Get-SafePath $fullTargetDir)
    if (-not $SkipAcl) { Assert-ProtectedDirectory $fullTargetDir }
    foreach ($name in $ownedNames) {
        $dest = Join-Path $fullTargetDir $name
        if ($receipt) {
            Assert-Digest $dest $receipt.files.$name
            [IO.File]::Move($dest, (Join-Path $stage ('previous-' + $name)))
            $backups += $name
        }
        [IO.File]::Move((Join-Path $stage $name), $dest)
        $published += $name
        Assert-Digest $dest $expected[$name]
    }
    if ($createStart) { $startHash = New-Shortcut $startPath $destExe }
    if ($createDesktop) { $desktopHash = New-Shortcut $desktopPath $destExe }
    if ($register) {
        if (-not $ownRegistry) {
            [void](New-Item -Path $uninstallRegPath)
            $createdRegistry = $true
            $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
            $uninstallCommand = '"{0}" -NoProfile -ExecutionPolicy Bypass -File "{1}" -Uninstall -TargetDir "{2}"' -f $psExe, $destInstaller, $fullTargetDir
            $values = @{
                OptiBoxInstallId = $installId; DisplayName = 'OptiBox'; InstallLocation = $fullTargetDir
                DisplayIcon = $destExe; UninstallString = $uninstallCommand
            }
            foreach ($k in $values.Keys) { Set-ItemProperty -LiteralPath $uninstallRegPath -Name $k -Value $values[$k] }
            foreach ($k in @('NoModify', 'NoRepair')) {
                [void](New-ItemProperty -LiteralPath $uninstallRegPath -Name $k -Value 1 -PropertyType DWord)
            }
        } else {
            $previousVersion = $reg.DisplayVersion
            $changedVersion = $true
        }
        Set-ItemProperty -LiteralPath $uninstallRegPath -Name 'DisplayVersion' -Value $displayVersion
    }
    $record = [ordered]@{
        schema = 1; product = $productId; id = $installId; scope = $scope; target = $fullTargetDir
        files = $expected; registry = $register; startHash = $startHash; startPath = $startPath
        desktopHash = $desktopHash; desktopPath = $desktopPath
    }
    $newRecord = Join-Path $stage $receiptName
    [IO.File]::WriteAllText($newRecord, ($record | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($true))
    if (-not $SkipAcl) { Set-AdminOnlyFileAcl $newRecord }
    if ($receipt) {
        [IO.File]::Replace($newRecord, $receiptPath, (Join-Path $stage ('previous-' + $receiptName)))
        $backups += $receiptName
    } else { [IO.File]::Move($newRecord, $receiptPath) }
} catch {
    # Roll back only objects created or moved by this invocation. Keep the
    # staging directory for manual recovery if any compensation fails.
    Write-Warning "Install failed; attempting rollback. Inspect staging directory: $stage"
    if ($createdRegistry) { Remove-Item -LiteralPath $uninstallRegPath -Force }
    if ($changedVersion) { Set-ItemProperty -LiteralPath $uninstallRegPath -Name 'DisplayVersion' -Value $previousVersion }
    if ($createStart -and $startHash) { Remove-OwnedFile $startPath $startHash }
    if ($createDesktop -and $desktopHash) { Remove-OwnedFile $desktopPath $desktopHash }
    foreach ($name in $published) { Remove-OwnedFile (Join-Path $fullTargetDir $name) $expected[$name] }
    foreach ($name in $backups) {
        [IO.File]::Move((Join-Path $stage ('previous-' + $name)), (Join-Path $fullTargetDir $name))
    }
    if ($createdTarget) { Remove-EmptyDirectory $fullTargetDir }
    throw
}

foreach ($name in $backups) { [IO.File]::Delete((Join-Path $stage ('previous-' + $name))) }
Remove-EmptyDirectory $stage
Write-Host "[OK] Installed: $destExe ($displayVersion)" -ForegroundColor Green
