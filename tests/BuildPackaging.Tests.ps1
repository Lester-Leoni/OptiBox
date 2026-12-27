# Run from build.ps1 after the packaging functions have been defined.
# No applications are started. The "exe" is a small synthetic data file.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$temp = Join-Path ([IO.Path]::GetTempPath()) ('OptiBox package ' + [guid]::NewGuid().ToString('N'))
$sample = Join-Path $temp 'Sample.exe'
$archive = Join-Path $temp 'sample.zip'
[void][IO.Directory]::CreateDirectory($temp)
try {
    [IO.File]::WriteAllBytes($sample, [byte[]](1, 2, 3, 4))
    $expected = @{ 'Sample.exe' = (Get-FileHash -LiteralPath $sample -Algorithm SHA256).Hash }
    $reader = [IO.File]::OpenRead($sample)
    try {
        if ((Get-PackageDigest $sample) -ne $expected['Sample.exe']) { throw 'Shared read digest mismatch.' }
        New-DeploymentZip $archive $temp @('Sample.exe')
        Assert-Package $archive $expected
    } finally { $reader.Dispose() }

    $mismatch = $false
    try { Assert-Package $archive @{ 'Sample.exe' = ('0' * 64) } }
    catch {
        if ($_.Exception.Message -notlike 'ZIP hash mismatch:*') { throw }
        $mismatch = $true
    }
    if (-not $mismatch) { throw 'Invalid ZIP digest accepted.' }

    $exclusive = [IO.File]::Open($sample, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
    try {
        $blocked = $false
        try { (Open-PackageInput $sample -Retries 1).Dispose() }
        catch [IO.IOException] {
            if (($_.Exception.GetBaseException().HResult -band 0xffff) -ne 32) { throw }
            $blocked = $true
        }
        if (-not $blocked) { throw 'Exclusive lock ignored.' }

        # Release the existing handle asynchronously, without starting another process.
        $worker = [PowerShell]::Create()
        try {
            [void]$worker.AddScript('param($handle) Start-Sleep -Milliseconds 300; $handle.Dispose()').AddArgument($exclusive)
            $pending = $worker.BeginInvoke()
            if ((Get-PackageDigest $sample) -ne $expected['Sample.exe']) { throw 'Retry digest mismatch.' }
            [void]$worker.EndInvoke($pending)
            if ($worker.HadErrors) { throw 'Test handle release failed.' }
        } finally { $worker.Dispose() }
    } finally { $exclusive.Dispose() }
    Write-Host '[OK] 4 packaging checks: shared read, digest rejection, persistent lock, transient lock.'
} finally {
    [IO.File]::Delete($archive)
    [IO.File]::Delete($sample)
    [IO.Directory]::Delete($temp, $false)
}
