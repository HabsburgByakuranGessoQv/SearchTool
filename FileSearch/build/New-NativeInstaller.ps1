#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CandidateReceipt,
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][string]$Version,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9 .&-]{0,69}$')][string]$Manufacturer = 'SearchTool',
    [string]$SigningCertificateThumbprint,
    [uri]$TimestampUrl,
    [string]$SigningStore = 'CurrentUser'
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. (Join-Path $PSScriptRoot 'NativeReleaseSigning.ps1')
. (Join-Path $PSScriptRoot 'NativeInstallerPayload.ps1')
$tableSource = Join-Path $PSScriptRoot 'NativeInstallerTables.ps1'
$tableSourceSha = (Get-FileHash -LiteralPath $tableSource -Algorithm SHA256).Hash
. $tableSource
$signer = New-NativeReleaseSigner $PSBoundParameters
$repo = (git -C $PSScriptRoot rev-parse --show-toplevel).Trim()
if ($LASTEXITCODE) { throw 'Run from the SearchTool repository.' }
$work = (Get-Item -LiteralPath (Join-Path (Split-Path -Parent $repo) '_local/SearchTool/build')).FullName
$workPrefix = $work + [IO.Path]::DirectorySeparatorChar
$out = [IO.Path]::GetFullPath($Output)
if (!$out.StartsWith($workPrefix,[StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $out)) {
    throw 'Choose a new installer output under _local/SearchTool/build.'
}
if ($Version -cnotmatch '^(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,4})$' -or
    [int]$Matches[1] -gt 255 -or [int]$Matches[2] -gt 255 -or [int]$Matches[3] -gt 65535) {
    throw 'Use an MSI product version with three numeric fields (255.255.65535 maximum).'
}

function OrdinaryItem([string]$path,[bool]$directory) {
    $file = Get-Item -LiteralPath $path -Force
    if ($file.PSIsContainer -ne $directory) { throw "Unexpected item type: $path" }
    for ($item = $file; $item; $item = if ($item.PSIsContainer) { $item.Parent } else { $item.Directory }) {
        if ($item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Linked input or destination: $($item.FullName)" }
    }
    $file
}
function Digest([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
function Json([string]$path) { Get-Content -LiteralPath $path -Raw -Encoding utf8 | ConvertFrom-Json -Depth 30 }

$null = OrdinaryItem (Split-Path -Parent $out) $true
$receiptFile = OrdinaryItem $CandidateReceipt $false
$authorSha = Digest $PSCommandPath
$receiptBytes = [IO.File]::ReadAllBytes($receiptFile.FullName)
$receiptSha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($receiptBytes))
$candidate = [Text.UTF8Encoding]::new($false,$true).GetString($receiptBytes).TrimStart([char]0xFEFF) | ConvertFrom-Json -Depth 30
if (!$receiptFile.FullName.StartsWith($workPrefix,[StringComparison]::OrdinalIgnoreCase) -or
    $candidate.kind -cne 'OrdinaryNativePreviewCandidate' -or $candidate.archiveVerified -ne $true -or
    $candidate.productionData -ne $true -or $candidate.sourceCommit -cnotmatch '^[a-f0-9]{40}$' -or
    $candidate.zipSha256 -cnotmatch '^[A-F0-9]{64}$' -or $candidate.zipBytes -le 0) {
    throw 'A verified native production candidate receipt is required.'
}
if ([bool]$candidate.publisherSigning -ne [bool]$signer -or ($signer -and
    (!$candidate.sameSource -or $candidate.publisherSigning.thumbprint -cne $signer.thumbprint -or
    $candidate.publisherSigning.subject -cne $signer.subject))) {
    throw 'The production ZIP and MSI must use the same verified publisher, or both be unsigned QA builds.'
}
$zip = OrdinaryItem $candidate.zip $false
if (!$zip.FullName.StartsWith($receiptFile.DirectoryName + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase) -or
    $zip.Length -ne $candidate.zipBytes) { throw 'Candidate archive is outside the receipt directory or has changed.' }
$shaByPath = [ordered]@{
    'file-manifest.json' = $candidate.outerManifestSha256
    'SearchTool.exe' = $candidate.sha256
    'preview.exe' = $candidate.previewSha256
    'layout.json' = $candidate.layoutSha256
    'program.tar.xz' = $candidate.imageSha256
    'bootstrap/xzdec.exe' = $candidate.decoderSha256
    'cli/Search.Cli.exe' = $candidate.sha256
    'mcp/Search.Mcp.exe' = $candidate.sha256
    'licenses/NativeDesktop/inventory.json' = $candidate.nativeNotices.inventorySha256
}
if ($candidate.runtimeIdentity -cne (ItemId "v1:$($candidate.layoutSha256):$($candidate.imageSha256):$($candidate.decoderSha256)") -or
    @($shaByPath.Values | Where-Object { $_ -cnotmatch '^[A-F0-9]{64}$' }).Count) {
    throw 'Frozen candidate anchors differ from the receipt.'
}
$staging = Join-Path $out 'payload'
$archive = [IO.File]::Open($zip.FullName,'Open','Read','Read')
try {
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($archive)) -cne $candidate.zipSha256) {
        throw 'Candidate ZIP digest differs.'
    }
    $archive.Position = 0
    $container = [IO.Compression.ZipArchive]::new($archive,[IO.Compression.ZipArchiveMode]::Read,$true)
    try {
        [IO.Directory]::CreateDirectory($staging) | Out-Null
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $container.Entries) {
            $path = $entry.FullName
            if ($path -cnotmatch '^[A-Za-z0-9_-][A-Za-z0-9_.-]*(/[A-Za-z0-9_-][A-Za-z0-9_.-]*)*$' -or
                $path -match '(^|/)(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|/|$)|\.(?:/|$)' -or !$names.Add($path)) {
                throw "Invalid or duplicate installer payload path: $path"
            }
            $file = Join-Path $staging $path
            [IO.Directory]::CreateDirectory((Split-Path -Parent $file)) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$file)
        }
    } finally { $container.Dispose() }
} finally { $archive.Dispose() }
& (Join-Path $repo 'FileSearch/build/verify-package.ps1') -PackageDirectory $staging | Write-Host
foreach ($anchor in $shaByPath.Keys) {
    if ((Digest (Join-Path $staging $anchor)) -cne $shaByPath[$anchor]) { throw "Frozen payload anchor differs: $anchor" }
}
if ($signer) {
    foreach ($entry in 'SearchTool.exe','preview.exe','cli/Search.Cli.exe','mcp/Search.Mcp.exe') {
        Assert-NativeReleaseSignature (Join-Path $staging $entry) $signer
    }
}

$packageCode = ([guid]::NewGuid()).ToString('B').ToUpperInvariant()
$tables = Join-Path $out 'tables'
$manifest = @(Json (Join-Path $staging 'file-manifest.json'))
$manifest += @{path='file-manifest.json';bytes=(Get-Item -LiteralPath (Join-Path $staging 'file-manifest.json')).Length;
    sha256=$candidate.outerManifestSha256}
$tablePlan = New-NativeInstallerTables $tables $manifest $Version $Manufacturer $packageCode $candidate

$cab = Join-Path $out 'payload.cab'
$ddf = Join-Path $out 'payload.ddf'
[IO.File]::WriteAllLines($ddf,$tablePlan.cabLines,[Text.Encoding]::ASCII)
$cabTool = Join-Path $env:SystemRoot 'System32/makecab.exe'
Push-Location -LiteralPath $out
try {
    & $cabTool /F $ddf *> (Join-Path $out 'makecab.log')
    if ($LASTEXITCODE -or !(Test-Path -LiteralPath $cab -PathType Leaf)) { throw 'Windows cabinet creation failed.' }
} finally { Pop-Location }
$msi = Join-Path $out "SearchTool-$Version-x64.msi"
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $view = $record = $null
$tableFiles = @(Get-ChildItem -LiteralPath $tables -Filter '*.idt' | Sort-Object Name)
$verification = Join-Path $out 'verification'
$readback = Join-Path $verification 'tables'
$readbackMsi = Join-Path $verification 'readback.msi'
try {
    $database = CallMsi $installer 'OpenDatabase' @([string]$msi,[int]3)
    foreach ($tableFile in $tableFiles) {
        $null = CallMsi $database 'Import' @([string]$tables,[string]$tableFile.Name)
    }
    $view = CallMsi $database 'OpenView' @('SELECT `Name`, `Data` FROM `_Streams`')
    $null = CallMsi $view 'Execute' $null
    $record = CallMsi $installer 'CreateRecord' @([int]2)
    $null = $record.GetType().InvokeMember('StringData',[Reflection.BindingFlags]::SetProperty,$null,$record,@([int]1,'payload.cab'))
    $null = CallMsi $record 'SetStream' @([int]2,[string]$cab)
    $null = CallMsi $view 'Modify' @([int]1,$record)
    $null = CallMsi $database 'Commit' $null
} finally {
    ReleaseMsi $record
    ReleaseMsi $view
    ReleaseMsi $database
    ReleaseMsi $installer
}

if ($signer) { Set-NativeReleaseSignature $msi $signer }
$sealedMsiSha = Digest $msi
[IO.Directory]::CreateDirectory($verification) | Out-Null
[IO.File]::Copy($msi,$readbackMsi,$false)
if ((Digest $readbackMsi) -cne $sealedMsiSha) { throw 'The verification copy differs from the finished MSI.' }
Export-NativeInstallerTables $readbackMsi $readback
$tablesVerified = Assert-NativeInstallerTables $tables $readback
$extracted = Expand-NativeInstallerPayload $readbackMsi $verification (Digest $cab) (Join-Path $out 'expand.log')
$installedFiles = @(Get-ChildItem -LiteralPath $extracted -File -Force)
if ($installedFiles.Count -ne $tablePlan.payload.Count) { throw 'The embedded MSI file count differs.' }
foreach ($file in $installedFiles) {
    $expected = $tablePlan.payload[$file.Name]
    if (!$expected -or $file.Length -ne $expected.bytes -or (Digest $file.FullName) -cne $expected.sha256) {
        throw "The finished MSI payload differs: $($file.Name)"
    }
}
if ((Digest $receiptFile.FullName) -cne $receiptSha -or (Digest $PSCommandPath) -cne $authorSha -or
    (Digest $tableSource) -cne $tableSourceSha) {
    throw 'The authoring script or candidate receipt changed during the build.'
}
$publisherSigning = if ($signer) {
    Assert-NativeReleaseSignature $msi $signer
    $signer | Select-Object thumbprint,subject,timestampUrl
}
if ((Digest $msi) -cne $sealedMsiSha) { throw 'The frozen MSI changed during verification.' }
Remove-Item -LiteralPath $readbackMsi
$msiReceipt = [ordered]@{
    kind='SearchToolNativeMsiPrototype';version=$Version;sourceCommit=$candidate.sourceCommit
    authorScriptSha256=$authorSha;tableSourceSha256=$tableSourceSha;candidateReceiptSha256=$receiptSha;candidateZipSha256=$candidate.zipSha256
    outerManifestSha256=$candidate.outerManifestSha256;launcherSha256=$candidate.sha256
    productCode=$tablePlan.productCode;upgradeCode=$tablePlan.upgradeCode;packageCode=$packageCode;manufacturer=$Manufacturer
    installTarget='%LOCALAPPDATA%\Programs\SearchTool';installScope='per-user x64';shortcut='Start menu / SearchTool'
    msi=$msi;msiSha256=$sealedMsiSha;msiBytes=(Get-Item -LiteralPath $msi).Length;cabSha256=Digest $cab
    fileCount=$tablePlan.payload.Count;msiTablesVerified=$tablesVerified;embeddedPayloadVerified=$true
    signingStatus=(Get-AuthenticodeSignature -LiteralPath $msi).Status.ToString()
    publisherSigning=$publisherSigning;finalBytesPreservedDuringVerification=$true;guestExecuted=$false;distributionReady=$false
}
$receiptPath = Join-Path $out 'installer-receipt.json'
$msiReceipt | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $receiptPath -Encoding utf8NoBOM
Write-Output $receiptPath
