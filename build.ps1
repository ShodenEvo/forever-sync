[CmdletBinding(DefaultParameterSetName = 'Certificate')]
param(
    [Parameter(ParameterSetName = 'Certificate')]
    [ValidatePattern('^[0-9A-Fa-f]{40}$')]
    [string]$CertificateThumbprint,
    [Parameter(ParameterSetName = 'Certificate')]
    [switch]$MachineStore,
    [Parameter(Mandatory, ParameterSetName = 'ArtifactSigning')]
    [string]$SigningMetadata,
    [Parameter(Mandatory, ParameterSetName = 'ArtifactSigning')]
    [string]$SigningClientDll,
    [Parameter(Mandatory, ParameterSetName = 'Local')]
    [switch]$LocalBuild
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$project = Join-Path $PSScriptRoot 'desktop\ForeverSync.csproj'
$dist = Join-Path $PSScriptRoot 'dist'
$signingScript = Join-Path $PSScriptRoot 'scripts\Sign-ReleaseFile.ps1'
if (!$LocalBuild) {
    if ($PSCmdlet.ParameterSetName -eq 'ArtifactSigning') {
        $metadataPath = (Get-Item -LiteralPath $SigningMetadata).FullName
        $metadata = Get-Content -LiteralPath $metadataPath -Raw | ConvertFrom-Json
        if (!$metadata.Endpoint -or !$metadata.CodeSigningAccountName -or !$metadata.CertificateProfileName) {
            throw 'The signing metadata must specify Endpoint, CodeSigningAccountName and CertificateProfileName.'
        }
        $providerArgs = @('/dlib', (Get-Item -LiteralPath $SigningClientDll).FullName, '/dmdf', $metadataPath)
    } else {
        if (!$CertificateThumbprint) {
            throw 'Public release requires -CertificateThumbprint or -SigningMetadata and -SigningClientDll. For local testing, use -LocalBuild.'
        }
        $scope = if ($MachineStore) { 'LocalMachine' } else { 'CurrentUser' }
        $cert = Get-Item -LiteralPath "Cert:\$scope\My\$CertificateThumbprint"
        if (!$cert.HasPrivateKey -or $cert.Subject -eq $cert.Issuer -or $cert.NotBefore -gt (Get-Date) -or $cert.NotAfter -lt (Get-Date)) {
            throw 'Select a current, CA-issued code-signing certificate with access to its signing key.'
        }
        $providerArgs = @('/sha1', $CertificateThumbprint, '/s', 'My')
        if ($MachineStore) { $providerArgs += '/sm' }
    }
    $kits = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10\bin'
    $signtool = Get-ChildItem -Path (Join-Path $kits '*\x64\signtool.exe') -File |
        Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
    if (!$signtool) { throw 'Install the x64 Signing Tools component of the Windows SDK before building a public release.' }
}

$target = if ($LocalBuild) { 'local' } else { 'release' }
$clientDir = Join-Path $dist "$target\windows-x64"
$stageName = '.build-' + [guid]::NewGuid().ToString('N')
$stage = [IO.Directory]::CreateDirectory((Join-Path $dist $stageName)).FullName
try {
    $publishDir = Join-Path $stage 'publish'
    $publishArgs = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '--artifacts-path', (Join-Path $stage 'artifacts'), '-o', $publishDir, '--nologo',
        '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true', '-p:DebugType=None', '-p:DebugSymbols=false')
    if (!$LocalBuild) {
        $settingsFile = Join-Path $stage 'signing.json'
        @{ Tool = $signtool.FullName; ProviderArguments = $providerArgs } |
            ConvertTo-Json | Set-Content -LiteralPath $settingsFile -Encoding UTF8
        $publishArgs += "-p:ForeverSyncSigningDirectory=$stage"
    }
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw 'The Windows client build failed.' }
    $executable = Join-Path $publishDir 'ForeverSync.exe'
    if (!$LocalBuild) {
        & $signingScript -FilePath $executable -SettingsFile $settingsFile
    }
    $fileVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($executable)
    $version = '{0}.{1}.{2}' -f $fileVersion.FileMajorPart, $fileVersion.FileMinorPart, $fileVersion.FileBuildPart
    $installerDir = Join-Path $stage 'installer'
    $installerProject = Join-Path $PSScriptRoot 'installer\ForeverSync.wixproj'
    & dotnet build $installerProject -c Release --nologo "-p:ClientExe=$executable" "-p:ClientVersion=$version" `
        "-p:IntermediateOutputPath=$stage\wix-obj\" "-p:OutputPath=$installerDir\"
    if ($LASTEXITCODE -ne 0) { throw 'The Windows installer build failed.' }
    $installer = Join-Path $installerDir 'ForeverSync-Setup-x64.msi'
    if (!$LocalBuild) { & $signingScript -FilePath $installer -SettingsFile $settingsFile }

    $portable = Join-Path $stage 'ForeverSync-Portable-x64.zip'
    $zip = [IO.Compression.ZipFile]::Open($portable, [IO.Compression.ZipArchiveMode]::Create)
    try {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $executable, 'ForeverSync.exe')
        [void]$zip.CreateEntry('portable.flag')
    } finally { $zip.Dispose() }

    [void][IO.Directory]::CreateDirectory($clientDir)
    $blockMap = Join-Path $stage 'ForeverSync.blocks.json'
    & dotnet run --project (Join-Path $PSScriptRoot 'tools\UpdateMap') -c Release -- $executable $blockMap
    if ($LASTEXITCODE -ne 0) { throw 'The incremental update map build failed.' }
    foreach ($artifact in @($executable, $installer, $portable, $blockMap)) {
        $destination = Join-Path $clientDir (Split-Path $artifact -Leaf)
        if (Test-Path -LiteralPath $destination) {
            [IO.File]::Replace($artifact, $destination, [NullString]::Value)
        } else {
            [IO.File]::Move($artifact, $destination)
        }
    }
} finally {
    $resolved = (Resolve-Path -LiteralPath $stage).Path
    if ((Split-Path $resolved -Parent) -eq (Resolve-Path -LiteralPath $dist).Path -and
        (Split-Path $resolved -Leaf) -eq $stageName) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}

$serverZip = Join-Path $dist 'forever-sync-server.zip'
$backend = Join-Path $PSScriptRoot 'backend'
$temporary = Join-Path $dist ([guid]::NewGuid().ToString('N') + '.tmp')
try {
    $archive = [IO.Compression.ZipFile]::Open($temporary, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in @('public/api.php', 'public/.htaccess', 'schema.sql', 'config.example.php', 'HOSTING.md')) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $backend $file), $file)
        }
    } finally { $archive.Dispose() }
    Move-Item -LiteralPath $temporary -Destination $serverZip -Force
} finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
}
Write-Output $clientDir
Write-Output $serverZip
