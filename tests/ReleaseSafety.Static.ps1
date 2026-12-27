# Static build gate. Does NOT dot-source either script, start processes, change
# credentials, touch the registry, create shortcuts or mutate the filesystem.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$project = Split-Path -Parent $PSScriptRoot
$script:checks = 0
function Check([bool]$Condition, [string]$Label) {
    if (-not $Condition) { throw "Release safety regression: $Label" }
    $script:checks++
}

function Read-Script([string]$Name) {
    $path = Join-Path $project $Name
    $tokens = $null
    $errors = $null
    $tree = [Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
    Check ($errors.Count -eq 0) "$Name syntax"
    Check ([BitConverter]::ToString([IO.File]::ReadAllBytes($path),0,3) -eq 'EF-BB-BF') "$Name UTF-8 BOM"
    return $tree
}

function CommandList($Tree) {
    return @($Tree.FindAll({ param($a) $a -is [Management.Automation.Language.CommandAst] }, $true))
}
function MustPrecede([string]$Text, [string]$Earlier, [string]$Later) {
    $a = $Text.IndexOf($Earlier,[StringComparison]::Ordinal)
    $b = $Text.IndexOf($Later,[StringComparison]::Ordinal)
    Check ($a -ge 0 -and $a -lt $b) "'$Earlier' must precede '$Later'"
}

$setup = Read-Script 'install.ps1'
$bootstrap = Read-Script 'setup.ps1'
$build = Read-Script 'build.ps1'
$setupCommands = @(CommandList $setup)
$bootstrapCommands = @(CommandList $bootstrap)
$buildCommands = @(CommandList $build)
$src = $setup.Extent.Text
$bootSrc = $bootstrap.Extent.Text
$pipeline = $build.Extent.Text

# Do not let a test or installer become a second trust-store, certificate or
# process-control tool. File deletion must use the fixed receipt names only.
foreach ($forbidden in @('Import-Certificate','New-SelfSignedCertificate','Stop-Process','Start-Process','Invoke-Expression')) {
    $bad = @($setupCommands | Where-Object { $_.GetCommandName() -eq $forbidden })
    Check ($bad.Count -eq 0) "installer invokes $forbidden"
}
foreach ($forbidden in @('Import-Certificate','New-SelfSignedCertificate','Stop-Process','Remove-Item','Invoke-Expression')) {
    $bad = @($bootstrapCommands | Where-Object { $_.GetCommandName() -eq $forbidden })
    Check ($bad.Count -eq 0) "bootstrapper invokes $forbidden"
}
Check ($bootSrc -notmatch 'Cert:\\LocalMachine|X509Store') 'bootstrapper machine certificate store access'
Check ($bootSrc -notmatch 'Start-Process\s+-FilePath\s+[''"]powershell\.exe[''"]') 'bootstrapper must use full System32 powershell.exe path'
Check ($bootSrc -notmatch 'Start-Process\b[^\r\n]*-ArgumentList\s+\$argList\b') 'bootstrapper must pass pre-quoted string to Start-Process -ArgumentList'
MustPrecede $bootSrc 'Assert-SignedFiles' 'Start-Process'
MustPrecede $bootSrc 'Assert-Digest' 'Start-Process'
Check ($src -notmatch 'Cert:\\LocalMachine|X509Store') 'machine certificate store access'
$remove = @($setupCommands | Where-Object { $_.GetCommandName() -eq 'Remove-Item' })
foreach ($cmd in $remove) {
    Check ($cmd.Extent.Text -ceq 'Remove-Item -LiteralPath $uninstallRegPath -Force') 'unexpected installer removal'
}
$recursive = @(($setupCommands + $buildCommands) | Where-Object {
    $_.GetCommandName() -eq 'Remove-Item' -and $_.Extent.Text -match '-Recurse'
})
Check ($recursive.Count -eq 0) 'recursive removal'
Check ($src.Contains('[IO.Directory]::Delete($safe, $false)')) 'only remove empty installation directories'
Check ($src.Contains('if ($startHash) { Remove-OwnedFile $startPath $startHash }')) 'Start Menu link ownership'
Check ($src.Contains('if ($desktopHash) { Remove-OwnedFile $desktopPath $desktopHash }')) 'desktop link ownership'
Check ($src.Contains('if ($shell.CreateShortcut($Path).TargetPath -ine $Target)')) 'shortcut target verification'
Check ($src.Contains('WinGet-NOTICES.txt') -and $src.Contains('.VersionInfo.ProductVersion')) 'notices and prerelease version'
Check ($src.Contains('if ($PurgeData) { throw')) 'implicit data purge'
Check ($src.Contains('$ExpectedSignerThumbprint')) 'external publisher pin'
Check ($src.Contains('if (-not $ExpectedManifestSha256 -and -not $ExpectedSignerThumbprint)')) 'independent trust anchor required'
Check ($src.Contains('AllowDevInstall')) 'dev/unsigned install opt-in gate'
Check ($pipeline.Contains('Set-AuthenticodeSignature') -and $pipeline.Contains('$stagedInstaller') -and $pipeline.Contains('$stagedSetup')) 'signs OptiBox.exe, install.ps1 and setup.ps1'
Check ($pipeline.Contains('publicRelease') -and $pipeline.Contains('-TEST.zip')) 'marks unsigned/dev artifacts as TEST'
MustPrecede $src 'Assert-InstallScope $fullTargetDir' 'if ($Uninstall) {'
MustPrecede $src 'Assert-Receipt $receipt $fullTargetDir $scope' 'if ($Uninstall) {'
MustPrecede $src 'Assert-Digest (Join-Path $fullTargetDir $name)' 'if ($Uninstall) {'
MustPrecede $src 'Assert-Digest $sources[$name]' '[IO.File]::Copy('
MustPrecede $src 'Assert-Digest $staged $expected[$name]' '[IO.File]::Move((Join-Path $stage $name), $dest)'

Check ($pipeline -notmatch 'Sort-Object\s+LastWriteTime') 'timestamp-based executable selection'
Check ($pipeline.Contains('\bin\$Configuration\$tfm\OptiBox.exe')) 'exact current framework'
Check ($pipeline.Contains('[int]$counters.passed -lt 1')) 'no empty TRX'
Check ($pipeline.Contains('WinGet-NOTICES.txt') -and $pipeline.Contains('OptiBox-release.json')) 'release content'
Check ($pipeline.Contains('sourceSha256 = $sourceFingerprint')) 'source identity'
MustPrecede $pipeline 'if ($SkipTests -and -not $SkipPublish)' '& dotnet publish'
MustPrecede $pipeline '& dotnet publish' 'Invoke-CatalogCheck $exe $which'
MustPrecede $pipeline "Invoke-CatalogCheck $([char]36)exe ''" 'New-DeploymentZip $zipPath $appOut'
MustPrecede $pipeline 'New-DeploymentZip $zipPath $appOut' 'Assert-Package $zipPath $hashes'
Check ($pipeline.Contains("'-p:NuGetLockFilePath=packages.publish.lock.json', '-p:RestoreLockedMode=true'")) 'publish uses separate locked restore'
MustPrecede $pipeline 'Assert-Package $zipPath $hashes' '[IO.Directory]::Move($appOut, $finalApp)'
MustPrecede $pipeline 'Assert-Package $zipPath $hashes' '[IO.File]::Move($zipPath, $finalZip)'
foreach ($docName in @('README.md', 'AGENTS.md', 'КАРТА_ПРОЕКТА.md')) {
    $docPath = Join-Path $project $docName
    $docText = [IO.File]::ReadAllText($docPath, [Text.Encoding]::UTF8)
    Check ($docText -notmatch '\b(777|789|799|886)\b|\b(34|49)\s+(static|статических)') "$docName stale test/static counts"
}
Write-Host "[OK] $script:checks static release checks. No installation or build executed by this gate."
