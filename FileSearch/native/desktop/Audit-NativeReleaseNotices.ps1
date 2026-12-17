#Requires -Version 7.2
param(
    [Parameter(Mandatory)][string]$CandidateReceipt,
    [Parameter(Mandatory)][string]$Output
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeReleaseNotices.ps1')
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../..')).Path
$work = (Resolve-Path -LiteralPath (Join-Path (Split-Path -Parent $repo) '_local/SearchTool/build')).Path + [IO.Path]::DirectorySeparatorChar
$outputPath = [IO.Path]::GetFullPath($Output)
if (!$outputPath.StartsWith($work,[StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $outputPath)) {
    throw 'Use a fresh work output file.'
}

function Hash([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
function ReadJson([string]$path) { Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -Depth 100 }
function WorkFile([string]$path,[string]$sha,[long]$length=-1) {
    $file = Get-Item -LiteralPath $path -Force
    if (!$file.FullName.StartsWith($work,[StringComparison]::OrdinalIgnoreCase) -or $file.PSIsContainer -or
        $file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        ($length -ge 0 -and $file.Length -ne $length) -or $sha -cnotmatch '^[0-9A-F]{64}$' -or (Hash $file.FullName) -cne $sha) {
        throw "Frozen candidate file differs: $path"
    }
    $file.FullName
}

$candidate = ReadJson (Resolve-Path -LiteralPath $CandidateReceipt).Path
if ($candidate.kind -cne 'OrdinaryNativePreviewCandidate' -or $candidate.archiveVerified -ne $true -or
    $candidate.sourceCommit -cnotmatch '^[0-9a-f]{40}$') { throw 'Expected a verified bound candidate receipt.' }
$zip = WorkFile $candidate.zip $candidate.zipSha256 $candidate.zipBytes
$entry = WorkFile $candidate.candidate $candidate.sha256 $candidate.bytes
$packageDir = Split-Path -Parent $entry
if ($packageDir -ine $candidate.package) { throw 'Candidate launcher is outside its package.' }
$prefix=''
$portable=$candidate.portableLayout -eq 2
if ($portable) {
    . (Join-Path $PSScriptRoot 'PortableLayout.ps1')
    $prefix='Resources/'
    $original=Read-PortableSource $repo $candidate.sourceReceipt $candidate.sourceReceiptSha256
    $runtime=Join-Path (Split-Path -Parent $candidate.sourceReceipt) 'runtime-layout'
    if ($candidate.sameSource -or !$candidate.productionData -or !$candidate.nativeNotices -or
        $candidate.sourceZipSha256 -cne $original.zipSha256 -or $runtime -ine $candidate.runtimeLayout -or
        $candidate.launcherCommit -cnotmatch '^[0-9a-f]{40}$' -or $candidate.launcherCommit -cne $candidate.packagingCommit) {
        throw 'Incomplete portable layout provenance.'
    }
    git -C $repo cat-file -e "$($candidate.packagingCommit)^{commit}"
    if ($LASTEXITCODE) { throw 'Unknown launcher and packaging revision.' }
    foreach ($key in 'sourceCommit','releaseVersion','layoutSha256','imageSha256','decoderSha256','runtimeIdentity','previewSha256',
        'runtimeFiles','rustToolchainNoticeSha256','hostExeSha256','hostAssemblySha256','readerManifestSha256') {
        if ($candidate.$key -cne $original.$key) { throw "Reused component differs: $key" }
    }
    $proof=Read-PortableDesktop $original $candidate.desktopReceipt $candidate.desktopReceiptSha256 (Join-Path $packageDir 'Resources/desktop.xz') $candidate.sourceReceiptSha256
    foreach ($key in 'previewSha256','desktopPeBytes','desktopXzBytes','desktopXzSha256','encoderSha256') {
        if ($candidate.$key -cne $proof.$key) { throw "Desktop receipt differs: $key" }
    }
    $desktop=Join-Path $original.package 'preview.exe'
    foreach ($role in 'cli','mcp') {
        $new=$candidate.commandRoles.$role
        foreach ($key in 'name','sourceCommit','version','privateRuntime','exeSha256','assemblySha256') {
            if ($new.$key -cne $original.commandRoles.$role.$key) { throw "Reused $role field differs: $key" }
        }
        if ($new.launcherSha256 -cne $candidate.commandLauncherSha256 -or $new.launcherSha256 -ceq $candidate.sha256) {
            throw 'Portable launcher roles differ.'
        }
        $null=WorkFile (Join-Path $packageDir "$role/$($new.name).exe") $new.launcherSha256
    }
} else {
    if ($candidate.PSObject.Properties['portableLayout'] -or $candidate.sourceReceiptSha256) { throw 'Unknown portable layout.' }
    $desktop = WorkFile (Join-Path $packageDir 'preview.exe') $candidate.previewSha256
    $runtime = Join-Path (Split-Path -Parent $packageDir) 'runtime-layout'
}
$manifest = WorkFile (Join-Path $runtime 'file-manifest.json') $candidate.layoutSha256
$inner = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
foreach ($row in (ReadJson $manifest)) { $inner.Add($row.path,$row) }
$inventoryName = 'licenses/NativeDesktop/inventory.json'
$inventory = $inner[$inventoryName]
if (!$inventory) { throw 'Candidate native notice inventory is missing.' }
$inherited = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
foreach ($row in (ReadJson (WorkFile (Join-Path $runtime $inventoryName) $inventory.sha256 $inventory.bytes))) {
    $inherited.Add($row.crate,$row)
    foreach ($notice in $row.files) {
        $name = 'licenses/NativeDesktop/' + $notice.sha256 + '.txt'
        if (!$inner.ContainsKey($name) -or $inner[$name].sha256 -cne $notice.sha256) { throw "Unbound native notice: $name" }
    }
}
foreach ($notice in $inner.Values | Where-Object { $_.path -cmatch '^licenses/NativeDesktop/[0-9A-F]{64}\.txt$' }) {
    $null = WorkFile (Join-Path $runtime $notice.path) $notice.sha256 $notice.bytes
}

$manifests = @('FileSearch/native/desktop/Cargo.toml','FileSearch/native/desktop/Cargo.lock',
    'FileSearch/native/file-pipeline/Cargo.toml','FileSearch/native/file-pipeline/Cargo.lock')
git -C $repo diff --quiet $candidate.sourceCommit -- $manifests
if ($LASTEXITCODE) { throw 'Current dependency declarations differ from the frozen candidate.' }
$plan = Get-NativeReleaseNoticePlan $repo
$packages = @(foreach ($crate in ($plan.packages.Values | Sort-Object crate)) {
    $published = $inherited[$crate.crate]
    [pscustomobject]@{
        crate=$crate.crate; license=$crate.license; repository=$crate.repository; roles=$crate.roles
        candidateDeclaredLicense=$published.license; declaredInCandidate=($null -ne $published)
        candidateTextCount=@($published.files | Where-Object { $_ }).Count
        pinnedTextCount=@($published.files | Where-Object { $_.source }).Count
        sourceTexts=@($crate.files | ForEach-Object {
            [ordered]@{path=[IO.Path]::GetRelativePath($crate.source,$_.FullName).Replace('\','/');sha256=Hash $_.FullName}
        })
    }
})
$zipFile = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    $zipAnchors = [ordered]@{"${prefix}file-manifest.json"=$candidate.outerManifestSha256;"${prefix}layout.json"=$candidate.layoutSha256;
        'SearchTool.exe'=$candidate.sha256}
    if ($portable) {
        if ($zipFile.GetEntry('preview.exe') -or $zipFile.GetEntry('file-manifest.json')) { throw 'Mixed release layouts.' }
        $zipAnchors['Resources/desktop.xz']=$candidate.desktopXzSha256
        $zipAnchors['Resources/program.tar.xz']=$candidate.imageSha256
        $zipAnchors['Resources/bootstrap/xzdec.exe']=$candidate.decoderSha256
        $zipAnchors['cli/Search.Cli.exe']=$candidate.commandLauncherSha256
        $zipAnchors['mcp/Search.Mcp.exe']=$candidate.commandLauncherSha256
    } else { $zipAnchors['preview.exe']=$candidate.previewSha256 }
    if ($candidate.nativeNotices) {
        $noticeFiles = @($inner.Values | Where-Object { $_.path -cmatch '^licenses/NativeDesktop/(inventory\.json|[0-9A-F]{64}\.txt)$' })
        if ($candidate.nativeNotices.inventorySha256 -cne $inventory.sha256 -or
            $candidate.nativeNotices.crateCount -ne $packages.Count -or $inherited.Count -ne $packages.Count -or
            $candidate.nativeNotices.textCount -ne ($noticeFiles.Count - 1) -or
            @($packages | Where-Object { !$_.candidateTextCount -or $_.license -cne $_.candidateDeclaredLicense }).Count) {
            throw 'Native notice receipt differs from the locked package graph or embedded manifest.'
        }
        foreach ($notice in $noticeFiles) { $zipAnchors.Add($prefix+$notice.path,$notice.sha256) }
    }
    $toolchainNotices = @($inner.Values | Where-Object path -CMATCH '^licenses/RustToolchain/' | Sort-Object path)
    if ($candidate.rustToolchainNoticeSha256 -or $toolchainNotices.Count) {
        $copyright = $inner['licenses/RustToolchain/COPYRIGHT-library.html']
        if (!$copyright -or $copyright.sha256 -cne $candidate.rustToolchainNoticeSha256 -or
            !$inner.ContainsKey('licenses/RustToolchain/licenses/MIT.txt') -or
            !$inner.ContainsKey('licenses/RustToolchain/licenses/Apache-2.0.txt')) {
            throw 'Locked Rust standard library notices are incomplete.'
        }
        foreach ($notice in $toolchainNotices) {
            $null = WorkFile (Join-Path $runtime $notice.path) $notice.sha256 $notice.bytes
            $zipAnchors.Add($prefix+$notice.path,$notice.sha256)
        }
    }
    foreach ($name in $zipAnchors.Keys) {
        $members = @($zipFile.Entries | Where-Object FullName -CEQ $name)
        if ($members.Count -ne 1) { throw "Frozen ZIP member is missing or ambiguous: $name" }
        $member = $members[0].Open()
        try { $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($member)) }
        finally { $member.Dispose() }
        if ($digest -cne $zipAnchors[$name]) { throw "Frozen ZIP member differs: $name" }
    }
    $externalNotices = @($zipFile.Entries.FullName | Where-Object { $_.StartsWith($prefix+'licenses/NativeDesktop/',[StringComparison]::Ordinal) })
    if ($candidate.nativeNotices -and $externalNotices.Count -ne $noticeFiles.Count) {
        throw 'Frozen ZIP native notice count differs from embedded manifest.'
    }
}
finally { $zipFile.Dispose() }
$managedPaths = [ordered]@{host='core/Search.CoreHost.dll';cli='cli/Search.Cli.dll';mcp='mcp/Search.Mcp.dll';
    filterWorker='core/reader/ifilter-worker/Search.Worker.dll';readWorker='core/reader/text-worker/Search.ReadWorker.dll'}
$managedRoles = [ordered]@{}
foreach ($role in $managedPaths.Keys) {
    $name = $managedPaths[$role]
    if (!$inner.ContainsKey($name)) { $managedRoles[$role] = [ordered]@{present=$false}; continue }
    $record = $inner[$name]
    $asset = WorkFile (Join-Path $runtime $name) $record.sha256 $record.bytes
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($asset).ProductVersion
    $managedRoles[$role] = [ordered]@{present=$true;path=$name;sha256=$record.sha256;productVersion=$version;
        matchesCandidateSource=($version -cmatch ('\+' + $candidate.sourceCommit + '$'))}
}
$sameSourceFiles = @()
if ($candidate.sameSource -or $portable) {
    $sealed = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach ($record in $candidate.managedSources) { $sealed.Add($record.path,$record) }
    $sameSourceFiles = @(foreach ($record in ($inner.Values | Where-Object { $_.path -cmatch '(?:^|/)Search\.[^/]+\.(?:dll|exe)$' } | Sort-Object path)) {
        $asset = WorkFile (Join-Path $runtime $record.path) $record.sha256 $record.bytes
        $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($asset).ProductVersion
        $proof = $sealed[$record.path]
        if ($proof.sha256 -cne $record.sha256 -or $proof.productVersion -cne $version -or
            $version -cnotlike "*+$($candidate.sourceCommit)") { throw "Same-source managed file differs: $($record.path)" }
        [ordered]@{path=$record.path;sha256=$record.sha256;productVersion=$version}
    })
    if ($candidate.frozenQaRun -or $sameSourceFiles.Count -ne $sealed.Count -or
        @($managedRoles.Values | Where-Object { !$_.matchesCandidateSource }).Count -or
        $candidate.hostExeSha256 -cne $inner['core/Search.CoreHost.exe'].sha256 -or
        $candidate.hostAssemblySha256 -cne $inner['core/Search.CoreHost.dll'].sha256 -or
        $candidate.readerManifestSha256 -cne $inner['core/reader/file-manifest.json'].sha256) {
        throw 'Same-source managed role or Reader manifest differs from the candidate receipt.'
    }
    $readerRecord = $inner['core/reader/file-manifest.json']
    $null = WorkFile (Join-Path $runtime $readerRecord.path) $readerRecord.sha256 $readerRecord.bytes
}
$report = [ordered]@{
    kind='NativeReleaseNoticeAudit'; candidateSource=$candidate.sourceCommit; zipSha256=$candidate.zipSha256
    target=$plan.target; roles=$plan.roles; nativeCrates=$packages.Count; inheritedCrates=$inherited.Count
    absentFromCandidate=@($packages | Where-Object { !$_.declaredInCandidate } | ForEach-Object crate)
    candidateTextMissing=@($packages | Where-Object { !$_.candidateTextCount } | ForEach-Object crate)
    sourceTextMissing=@($packages | Where-Object { !$_.sourceTexts.Count } | ForEach-Object crate)
    sourceTextUnresolved=@($packages | Where-Object { !$_.sourceTexts.Count -and !$_.pinnedTextCount } | ForEach-Object crate)
    inheritedOnly=@($inherited.Keys | Where-Object { !$plan.packages.ContainsKey($_) } | Sort-Object)
    nativeNoticesInOuterZip=$externalNotices;rustToolchainNotices=@($toolchainNotices.path)
    managedRoles=$managedRoles;sameSourceFiles=$sameSourceFiles
    signatures=[ordered]@{desktop=(Get-AuthenticodeSignature -LiteralPath $desktop).Status.ToString();
        launcher=(Get-AuthenticodeSignature -LiteralPath $entry).Status.ToString()}
    packages=$packages
}
if ($portable) {
    foreach ($key in 'portableLayout','launcherCommit','packagingCommit','sourceReceiptSha256','sourceZipSha256','desktopReceiptSha256','desktopXzSha256','previewSha256') {
        $report[$key]=$candidate.$key
    }
}
$outputParent = Get-Item -LiteralPath (Split-Path -Parent $outputPath) -Force
if (!$outputParent.PSIsContainer -or $outputParent.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Use an ordinary work output directory.' }
$stream = [IO.File]::Open($outputPath,'CreateNew','Write','None')
try {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($report | ConvertTo-Json -Depth 10))
    $stream.Write($bytes,0,$bytes.Length)
} finally { $stream.Dispose() }
[pscustomobject]@{kind=$report.kind;nativeCrates=$report.nativeCrates;inheritedCrates=$report.inheritedCrates;
    absentFromCandidate=$report.absentFromCandidate.Count;candidateTextMissing=$report.candidateTextMissing.Count;
    sourceTextMissing=$report.sourceTextMissing.Count;sourceTextUnresolved=$report.sourceTextUnresolved.Count;
    signatures=$report.signatures} | ConvertTo-Json -Depth 5
