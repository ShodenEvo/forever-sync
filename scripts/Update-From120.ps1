[CmdletBinding()]
param([string]$Executable)
$ErrorActionPreference = 'Stop'
if (!$Executable) {
    $folder = (Get-ItemProperty -LiteralPath 'HKCU:\Software\EITS\Forever Sync' -ErrorAction SilentlyContinue).InstallPath
    if (!$folder) { throw 'Supply -Executable with the path to your portable or standalone ForeverSync.exe.' }
    $Executable = Join-Path $folder 'ForeverSync.exe'
}
$target = (Get-Item -LiteralPath $Executable).FullName
$plan = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'patch.json') -Raw | ConvertFrom-Json
if ((Get-FileHash -LiteralPath $target).Hash -ne $plan.Source) { throw 'This patch requires the published Forever Sync 1.2.0 executable.' }
$repo = 'ShodenEvo/forever-sync'
$release = Invoke-RestMethod "https://api.github.com/repos/$repo/releases/tags/v1.3.0" -UserAgent 'ForeverSync-Patch'
$asset = $release.assets | Where-Object name -ceq 'ForeverSync.exe'
if ($asset.digest -ne ('sha256:' + $plan.Target) -or $asset.size -ne $plan.Size) { throw 'Patch metadata differs from the public release.' }
$stage = Join-Path (Split-Path $target) ('.ForeverSync-' + [guid]::NewGuid().ToString('N') + '.tmp')
$buffer = New-Object byte[] 65536
function Copy-Bytes($InputStream, $OutputStream, [long]$Length) {
    while ($Length -gt 0) {
        $read = $InputStream.Read($buffer,0,[int][Math]::Min([long]$buffer.Length,$Length))
        if ($read -eq 0) { throw 'The update was interrupted.' }
        $OutputStream.Write($buffer,0,$read)
        $Length -= $read
    }
}
try {
    $old = [IO.File]::OpenRead($target)
    try {
        $out = [IO.File]::Open($stage,[IO.FileMode]::CreateNew)
        try {
            foreach ($run in $plan.Runs) {
                $length = [long]$run.Length
                if ($length -le 0 -or $out.Position + $length -gt $plan.Size) { throw 'Invalid patch range.' }
                if ($run.Source -ge 0) {
                    $old.Position = $run.Source
                    Copy-Bytes $old $out $length
                } else {
                    $request = [Net.HttpWebRequest]::Create("https://github.com/$repo/releases/download/v1.3.0/ForeverSync.exe")
                    $start = $out.Position
                    $end = $start + $length - 1
                    $request.AddRange([long]$start,[long]$end)
                    $response = $request.GetResponse()
                    try {
                        if ([int]$response.StatusCode -ne 206 -or $response.Headers['Content-Range'] -ne "bytes $start-$end/$($plan.Size)") {
                            throw 'The download server did not return the requested range.'
                        }
                        Copy-Bytes $response.GetResponseStream() $out $length
                    } finally { $response.Dispose() }
                }
            }
        } finally { $out.Dispose() }
    } finally { $old.Dispose() }
    if ((Get-FileHash -LiteralPath $stage).Hash -ne $plan.Target) { throw 'The reconstructed executable failed verification.' }
    Set-Content -LiteralPath $stage -Stream Zone.Identifier -Value @('[ZoneTransfer]', 'ZoneId=3') -Encoding ASCII
    [IO.File]::Replace($stage, $target, $target + '.previous')
    Write-Output "Forever Sync 1.3.0 is ready. Open $target to continue."
} finally { if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage } }
