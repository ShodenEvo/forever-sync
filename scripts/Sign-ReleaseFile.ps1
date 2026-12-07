param(
    [Parameter(Mandatory)][string]$FilePath,
    [Parameter(Mandatory)][string]$SettingsFile
)

$ErrorActionPreference = 'Stop'
$settings = Get-Content -LiteralPath $SettingsFile -Raw | ConvertFrom-Json
$providerArgs = @($settings.ProviderArguments)
$tool = $settings.Tool
& $tool sign /fd SHA256 /tr 'http://timestamp.acs.microsoft.com' /td SHA256 @providerArgs $FilePath
if ($LASTEXITCODE -ne 0) { throw "Signing or timestamping failed for $(Split-Path $FilePath -Leaf)." }

# /tw also makes a missing timestamp a warning. Treat warnings as failed releases.
& $tool verify /pa /all /tw $FilePath
if ($LASTEXITCODE -ne 0) { throw "Authenticode verification failed for $(Split-Path $FilePath -Leaf)." }
$signature = Get-AuthenticodeSignature -LiteralPath $FilePath
if ($signature.Status -ne 'Valid' -or !$signature.TimeStamperCertificate -or !$signature.SignerCertificate) {
    throw "A trusted, timestamped signature is required on $(Split-Path $FilePath -Leaf)."
}
Write-Output ("Verified {0}, signed by {1}" -f (Split-Path $FilePath -Leaf), $signature.SignerCertificate.Subject)
