#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$SourceJar,
    [string]$SourceModules,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$DotnetPath,
    [string]$BuildDirectory = '',
    [string]$PackageSource = '',
    [string]$NativePackagePath = '',
    [string]$CacheDirectory = ''
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$lock = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'component-lock.json') | ConvertFrom-Json
$transport = $lock.parser.transport
if ($transport.codec -cne 'jar-template-brotli-v1') { throw 'The compact parser codec is not locked.' }
$native = $transport.native
if (!$PackageSource) { $PackageSource = Join-Path (Split-Path -Parent $root) '_local/SearchTool/tools/offline-package-source' }
if (!$NativePackagePath) { $NativePackagePath = Join-Path (Split-Path -Parent $root) ('_local/SearchTool/tools/reader-production/' + $native.packageFile) }
if (!$CacheDirectory) { $CacheDirectory = Join-Path (Split-Path -Parent $root) '_local/SearchTool/tools/reader-production/transports' }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if (!$BuildDirectory) { $BuildDirectory = Split-Path -Parent $OutputDirectory }
foreach ($directory in $OutputDirectory, ([IO.Path]::GetFullPath($BuildDirectory)), ([IO.Path]::GetFullPath($CacheDirectory))) {
    for ($parent = [IO.DirectoryInfo]::new($directory); $parent; $parent = $parent.Parent) {
        if ($parent.Exists -and $parent.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw 'Compact parser build paths must not pass through a link.'
        }
    }
}
if ((Test-Path -LiteralPath $OutputDirectory) -and
    (!(Test-Path -LiteralPath $OutputDirectory -PathType Container) -or
     @(Get-ChildItem -LiteralPath $OutputDirectory -Force).Count -ne 0)) { throw 'Compact parser output must be empty.' }

function Assert-Asset([string]$Path, [long]$Bytes, [string]$Sha256) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -or $item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        $item.Length -ne $Bytes -or (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Sha256) {
        throw "Compact parser asset differs from the component lock: $Path"
    }
}

Assert-Asset $NativePackagePath $native.packageBytes $native.packageSha256
$scratch = (New-Item -ItemType Directory -Path (Join-Path $BuildDirectory ('parser-transport-' + [Guid]::NewGuid().ToString('N')))).FullName
$nativeArchive = Join-Path $scratch $native.packageFile
[IO.File]::Copy($NativePackagePath, $nativeArchive)
Assert-Asset $nativeArchive $native.packageBytes $native.packageSha256
$extract = (New-Item -ItemType Directory -Path (Join-Path $scratch 'native')).FullName
& (Join-Path $env:WINDIR 'System32/tar.exe') -x -f $nativeArchive -C $extract $native.libraryEntry $native.licenseEntry
if ($LASTEXITCODE -ne 0) { throw 'Cannot extract the locked compact parser support files.' }
$dll = Join-Path $extract $native.libraryEntry
$license = Join-Path $extract $native.licenseEntry
Assert-Asset $dll $native.libraryBytes $native.librarySha256
Assert-Asset $license $native.licenseBytes $native.licenseSha256

$project = Join-Path $PSScriptRoot 'parser-transport/ParserTransportBuild.csproj'
$bin = Join-Path $scratch 'bin'
& $DotnetPath restore $project --locked-mode --source $PackageSource "-p:ArtifactsPath=$scratch" -p:NuGetAudit=false --nologo | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Compact parser builder offline restore failed.' }
& $DotnetPath build $project -c Release --no-restore --artifacts-path $scratch -o $bin --nologo | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Compact parser builder compilation failed.' }
$null = [IO.Directory]::CreateDirectory($CacheDirectory)
function Build-LockedTransport($Recipe, [string]$InputPath, [string]$InputAlgorithm, [string]$InputHash, [string]$Name, [string[]]$Mode) {
    $source = Get-Item -LiteralPath $InputPath -Force
    if ($source.PSIsContainer -or $source.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        $source.Length -ne $Recipe.restoredBytes -or (Get-FileHash -LiteralPath $source.FullName -Algorithm $InputAlgorithm).Hash -ne $InputHash) {
        throw "Reader transport input differs from its original lock: $Name"
    }
    $path = Join-Path $scratch $Name
    $cache = Join-Path $CacheDirectory ($Recipe.compressedSha256 + '.br')
    if (Test-Path -LiteralPath $cache -PathType Leaf) {
        $entry = Get-Item -LiteralPath $cache -Force
        if (!$entry.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -and $entry.Length -eq $Recipe.compressedBytes) {
            [IO.File]::Copy($cache, $path)
            if ((Get-FileHash -LiteralPath $path).Hash -eq $Recipe.compressedSha256) { return }
            [IO.File]::Delete($path)
        }
    }
    $actual = & $DotnetPath --fx-version $Recipe.encoderRuntime (Join-Path $bin 'ParserTransportBuild.dll') `
        @Mode $source.FullName $path $InputHash | ConvertFrom-Json
    if ($LASTEXITCODE) { throw "Reader transport build failed: $Name" }
    foreach ($field in 'codec','compressedBytes','compressedSha256','restoredBytes','restoredSha256','decodedBytes','encoderRuntime') {
        if ($actual.$field -cne $Recipe.$field) { throw "Reader transport build differs from its lock: $Name $field" }
    }
    # Publish the complete, checked bytes in one rename, including when two builders race.
    $pending = Join-Path $CacheDirectory ([Guid]::NewGuid().ToString('N') + '.partial')
    try {
        [IO.File]::Copy($path, $pending)
        Assert-Asset $pending $Recipe.compressedBytes $Recipe.compressedSha256
        [IO.File]::Move($pending, $cache, $true)
    } finally { [IO.File]::Delete($pending) }
}
Build-LockedTransport $transport $SourceJar SHA512 $lock.parser.sha512 'tika-app-3.3.3.jar.br' @()
if ($SourceModules) {
    $image = $lock.runtime.moduleTransport
    Build-LockedTransport $image $SourceModules SHA256 $image.restoredSha256 'modules.br' @('--jimage')
}
if (!(Test-Path -LiteralPath $OutputDirectory)) { New-Item -ItemType Directory -Path $OutputDirectory | Out-Null }
[IO.File]::Move((Join-Path $scratch 'tika-app-3.3.3.jar.br'), (Join-Path $OutputDirectory 'tika-app-3.3.3.jar.br'))
if ($SourceModules) { [IO.File]::Move((Join-Path $scratch 'modules.br'), (Join-Path $OutputDirectory 'modules.br')) }
[IO.File]::Copy($dll, (Join-Path $OutputDirectory 'zlib1.dll'))
[IO.File]::Copy($license, (Join-Path $OutputDirectory 'ZLIB-LICENSE'))
$transport | Select-Object codec,compressedBytes,compressedSha256,restoredBytes,restoredSha256,decodedBytes,encoderRuntime
