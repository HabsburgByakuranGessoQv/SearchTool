# The approved same-source release is read-only. Reuse its signed-off bytes and
# runtime evidence without assembling a second managed runtime or desktop.
function Assert-PortableAsset([string]$path,[string]$digest,[long]$bytes=-1) {
    $item=Get-Item -LiteralPath $path -Force
    if ($item.PSIsContainer -or ($bytes -ge 0 -and $item.Length -ne $bytes) -or
        $digest -cnotmatch '^[A-F0-9]{64}$') { throw "Invalid portable asset: $path" }
    if ($item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Linked asset: $path" }
    for ($node=$item.Directory; $null -ne $node; $node=$node.Parent) {
        if ($node.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Linked asset: $path" }
    }
    if ((Hash $item.FullName) -cne $digest) { throw "Portable asset digest differs: $path" }
}

function Read-PortableSource($repo,$path,$digest) {
    Assert-PortableAsset $path $digest
    $original=ReadJson $path
    $root=Split-Path -Parent $path
    if (!$root.StartsWith((Join-Path (Split-Path -Parent $repo) '_local/SearchTool/build\'),[StringComparison]::OrdinalIgnoreCase) -or
        $original.kind -cne 'OrdinaryNativePreviewCandidate' -or !$original.sameSource -or !$original.archiveVerified -or
        !$original.productionData -or $original.publisherSigning -or $original.frozenQaRun -or $original.duplicateQaDesktopInImage -or
        $original.portableLayout -or $original.sourceCommit -cnotmatch '^[0-9a-f]{40}$' -or
        $original.releaseVersion -cnotmatch '^\d+\.\d+\.\d+$' -or !$original.nativeNotices -or !$original.managedSources -or
        $original.package -ine (Join-Path $root 'compact') -or
        $original.zip -ine (Join-Path $root "SearchTool_rust$($original.releaseVersion).zip")) {
        throw 'Expected a trusted, production same-source ZIP and its original work receipt.'
    }
    Assert-PortableAsset $original.zip $original.zipSha256 $original.zipBytes
    Assert-PortableAsset (Join-Path $original.package 'file-manifest.json') $original.outerManifestSha256
    Assert-PortableAsset (Join-Path $root 'runtime-layout/file-manifest.json') $original.layoutSha256
    foreach ($role in 'cli','mcp') {
        $record=$original.commandRoles.$role
        if ($record.name -cne (@{cli='Search.Cli';mcp='Search.Mcp'})[$role] -or
            $record.sourceCommit -cne $original.sourceCommit -or $record.launcherSha256 -cne $original.commandLauncherSha256) {
            throw "Command source differs: $role"
        }
    }
    git -C $repo diff --quiet $original.sourceCommit -- FileSearch/native/desktop/Cargo.toml FileSearch/native/desktop/Cargo.lock FileSearch/native/file-pipeline/Cargo.toml FileSearch/native/file-pipeline/Cargo.lock
    if ($LASTEXITCODE) { throw 'Native dependency declarations changed. Reusing the original license set is unsafe.' }
    $original
}

function Read-PortableDesktop($original,$path,$digest,$xz,$sourceDigest) {
    Assert-PortableAsset $path $digest
    $record=ReadJson $path
    if ($record.kind -cne 'DesktopXzV2' -or $record.portableLayout -ne 2 -or
        $record.sourceReceiptSha256 -cne $sourceDigest -or
        $record.decodedVerified -isnot [bool] -or !$record.decodedVerified -or
        $record.desktopPeBytes -le 0 -or $record.desktopPeBytes -gt 64MB -or
        $record.desktopXzBytes -le 0 -or $record.desktopXzBytes -gt 64MB -or
        $record.previewSha256 -cne $original.previewSha256 -or $record.decoderSha256 -cne $original.decoderSha256 -or
        $record.encoderSha256 -cne '855AADC2FE3EBC1ECB3B1E38E99DC517DBD12AF948CE515CB3749F1B4D5604CF') {
        throw 'Missing proof of a lossless desktop round trip for this release.'
    }
    Assert-PortableAsset (Join-Path $original.package 'preview.exe') $record.previewSha256 $record.desktopPeBytes
    Assert-PortableAsset $xz $record.desktopXzSha256 $record.desktopXzBytes
    $record
}

function Copy-PortableInputs($original,$package,$xz,$proof) {
    $rows=ReadJson (Join-Path $original.package 'file-manifest.json')
    foreach ($row in $rows) {
        $name=$row.path
        if ($name -cin 'SearchTool.exe','preview.exe','使用说明.txt','cli/Search.Cli.exe','mcp/Search.Mcp.exe') { continue }
        if ($name -cmatch '^mcp/(APACHE-2\.0-LICENSE\.txt|MCP-NOTICE\.md|MIT-LICENSE\.txt)$') {
            $target=Join-Path $package $name
        } elseif ($name -cin 'bootstrap/xzdec.exe','layout.json','program.tar.xz' -or
                  $name -cmatch '^(?:XZ-Notices|licenses/(?:NativeDesktop|RustToolchain))/(?:[a-zA-Z0-9_-][a-zA-Z0-9._-]*/)*[a-zA-Z0-9_-][a-zA-Z0-9._-]*$') {
            $target=Join-Path $package "Resources/$name"
        } else { throw "Unmapped source member: $name" }
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        [IO.File]::Copy((Join-Path $original.package $name),$target,$false)
        if ((Hash $target) -cne $row.sha256 -or (Get-Item -LiteralPath $target).Length -ne $row.bytes) {
            throw "Changed portable input: $name"
        }
    }
    $desktop=Join-Path $package 'Resources/desktop.xz'
    [IO.File]::Copy($xz,$desktop,$false)
    Assert-PortableAsset $desktop $proof.desktopXzSha256 $proof.desktopXzBytes
    & py -3 -B (Join-Path $PSScriptRoot '../file-pipeline/check_desktop_xz.py') $desktop $proof.desktopPeBytes
    if ($LASTEXITCODE) { throw 'Invalid standalone XZ structure.' }
}

function Write-PortableArchive($package,$zip,$rows) {
    $archive=[IO.Compression.ZipFile]::Open($zip,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($row in $rows) {
            $level=if ($row.path -clike '*.xz') { [IO.Compression.CompressionLevel]::NoCompression }
                   else { [IO.Compression.CompressionLevel]::Optimal }
            $null=[IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,(Join-Path $package $row.path),$row.path,$level)
        }
    } finally { $archive.Dispose() }
}
