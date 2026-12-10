[CmdletBinding()]
param([Parameter(Mandatory)][string]$SourceExe, [Parameter(Mandatory)][string]$ReleaseDirectory, [Parameter(Mandatory)][string]$OutputZip)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$source = (Get-Item -LiteralPath $SourceExe).FullName
if ((Get-FileHash $source).Hash -ne 'cc882056e709fff29069f2fe4a3257753a63b73e5b31a5bffea96deef8707322') {
    throw 'Expected the published Forever Sync 1.2.0 executable.'
}
$target = Get-Item -LiteralPath (Join-Path $ReleaseDirectory 'ForeverSync.exe')
if ($target.VersionInfo.FileVersion -ne '1.3.0.0') { throw 'Expected Forever Sync 1.3.0.' }
$work = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N')))).FullName
$prior = Join-Path $work 'prior.json'
$plan = Join-Path $work 'patch.json'
$script = Join-Path $work 'Update-From120.ps1'
try {
    & dotnet run --project (Join-Path $PSScriptRoot '..\tools\UpdateMap') -c Release -- $source $prior
    if ($LASTEXITCODE) { throw 'Could not index the 1.2.0 executable.' }
    $old = Get-Content -LiteralPath $prior -Raw | ConvertFrom-Json
    $new = Get-Content -LiteralPath (Join-Path $ReleaseDirectory 'ForeverSync.blocks.json') -Raw | ConvertFrom-Json
    if ($new.Sha256 -ne (Get-FileHash $target.FullName).Hash) { throw 'Target map does not match the executable.' }
    $offsets = @{}
    $offset = 0L
    foreach ($block in $old.Blocks) { $offsets[$block.Sha256] = $offset; $offset += $block.Length }
    $runs = New-Object System.Collections.ArrayList
    foreach ($block in $new.Blocks) {
        $at = if ($offsets.ContainsKey($block.Sha256)) { $offsets[$block.Sha256] } else { -1L }
        $last = if ($runs.Count) { $runs[$runs.Count-1] }
        if ($last -and (($at -lt 0 -and $last.Source -lt 0) -or ($at -ge 0 -and $last.Source -ge 0 -and $last.Source + $last.Length -eq $at))) {
            $last.Length += $block.Length
        } else { [void]$runs.Add(@{Source=$at; Length=[long]$block.Length}) }
    }
    @{Source=$old.Sha256; Target=$new.Sha256; Size=$new.Size; Runs=$runs} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $plan -Encoding ASCII
    Remove-Item -LiteralPath $prior
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Update-From120.ps1') -Destination $script
    [IO.Compression.ZipFile]::CreateFromDirectory($work, $OutputZip)
} finally {
    foreach ($file in @($prior,$plan,$script)) { if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file } }
    [IO.Directory]::Delete($work)
}
