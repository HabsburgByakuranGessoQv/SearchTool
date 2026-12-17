#Requires -Version 7.0
param([string]$Configuration = 'Release', [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][switch]$NativeHeadless,
    [string]$SigningCertificateThumbprint, [uri]$TimestampUrl, [string]$SigningStore = 'CurrentUser')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeReleaseSigning.ps1')
$signer = New-NativeReleaseSigner $PSBoundParameters
if (!$NativeHeadless) { throw 'Only the Rust desktop runtime layout is supported.' }
$projectRoot = Split-Path -Parent $PSScriptRoot
$workspaceRoot = Split-Path -Parent $projectRoot
$sdk = Join-Path (Split-Path -Parent $workspaceRoot) '_local/SearchTool/tools/dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $sdk)) { $sdk = (Get-Command dotnet -ErrorAction Stop).Source }
$env:DOTNET_ROOT = Split-Path -Parent $sdk
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$usageSections = @((Get-Content -Raw -LiteralPath (Join-Path $workspaceRoot 'docs/usage/README.md')) -split '(?m)^## 构建和检查', 2)
if ($usageSections.Length -ne 2 -or [regex]::IsMatch($usageSections[0], '(?i)\b(?:https?://|www\.)')) {
    throw 'User-facing packaged help must be present and contain no web addresses.'
}
$destination = [System.IO.Path]::GetFullPath($OutputDirectory)
function AssertOrdinaryAncestors([string]$path) {
    $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    while ($null -eq $item) {
        $path = Split-Path -Parent $path
        if (!$path) { throw 'Package destination has no accessible parent.' }
        $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    }
    for (; $null -ne $item; $item = $item.Parent) {
        if (!$item.Attributes.HasFlag([IO.FileAttributes]::Directory) -or $item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw 'Package destination must not pass through a link.'
        }
    }
}
$icon = Join-Path $projectRoot 'native\desktop\assets\search.ico'
AssertOrdinaryAncestors (Split-Path -Parent $icon)
if (!(Test-Path -LiteralPath $icon -PathType Leaf)) { throw 'Application icon is missing; restore Assets\search.ico before packaging.' }
$iconItem = Get-Item -LiteralPath $icon -Force
if ($iconItem.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Application icon must be an ordinary file.' }
AssertOrdinaryAncestors $destination
if (Test-Path -LiteralPath $destination) {
    if (!(Test-Path -LiteralPath $destination -PathType Container) -or @(Get-ChildItem -LiteralPath $destination -Force).Count -ne 0) {
        throw 'Package destination must be a new or empty directory.'
    }
}
New-Item -ItemType Directory -Path $destination -Force | Out-Null
AssertOrdinaryAncestors $destination
# Use the filesystem spelling when comparing enumerated package files to generated paths.
$destination = (Get-Item -LiteralPath $destination).FullName
$feed = Join-Path (Split-Path -Parent $workspaceRoot) '_local/SearchTool/tools/offline-package-source'
AssertOrdinaryAncestors $feed
New-Item -ItemType Directory -Path $feed -Force | Out-Null
AssertOrdinaryAncestors $feed
if (@(Get-ChildItem -LiteralPath $feed -Force).Count -ne 0) { throw 'The offline package source must be empty.' }
# Runtime-specific restore must not replace the ordinary development obj assets.
# Keep the isolated build evidence; do not delete it or any existing output here.
$buildRoot = Join-Path (Join-Path (Split-Path -Parent $workspaceRoot) '_local/SearchTool/build') ('package-build-' + [Guid]::NewGuid().ToString('N'))
AssertOrdinaryAncestors $buildRoot
if (Test-Path -LiteralPath $buildRoot) { throw 'Package build directory already exists.' }
New-Item -ItemType Directory -Path $buildRoot | Out-Null
AssertOrdinaryAncestors $buildRoot
Write-Host "Isolated package build directory: $buildRoot"
$readerPayload = Join-Path $buildRoot 'reader-payload'
& (Join-Path $projectRoot 'reader-worker\build-reader.ps1') -OutputDirectory $readerPayload
$readerPayloadProperty = "-p:ReaderPayloadRoot=$readerPayload/"
$symbolFlags = @('-p:CopyOutputSymbolsToPublishDirectory=false')
function Publish-App([string]$Name, [string]$Target, [string]$RuntimePath, [string]$Artifacts = $buildRoot) {
    $project = Join-Path $projectRoot "src\$Name\$Name.csproj"
    $roleFlags = @()
    if ($Name -ceq 'Search.Cli') { $roleFlags += '-p:SearchToolExplicitCliData=true' }
    & $sdk restore $project -r win-x64 --locked-mode --source $feed "-p:ArtifactsPath=$Artifacts" -p:SelfContained=false -p:NuGetAudit=false --nologo @roleFlags
    if ($LASTEXITCODE -ne 0) { throw "Offline restore failed: $Name" }
    & $sdk publish $project -c $Configuration -r win-x64 --self-contained false --no-restore --artifacts-path $Artifacts -o $Target --nologo `
        -p:AppHostDotNetSearch=AppRelative "-p:AppHostRelativeDotNet=$RuntimePath" $readerPayloadProperty @symbolFlags @roleFlags
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $Name" }
    $apphost = [System.Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $Target "$Name.exe")))
    if (!$apphost.Contains("$RuntimePath$([char]0)", [StringComparison]::Ordinal)) { throw "Apphost path differs: $Name" }
}
$components = Get-Content -Raw -LiteralPath (Join-Path $projectRoot 'build\component-manifest.json') | ConvertFrom-Json
$lock = Get-Content -Raw -LiteralPath (Join-Path $projectRoot 'reader-worker\component-lock.json') | ConvertFrom-Json
$version = $components.runtimeVersion
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'The private .NET runtime version must be pinned.' }
$deployment = 'win-x64 headless Host and helpers with private Core runtime'
Publish-App Search.CoreHost (Join-Path $destination 'core') 'reader/runtime'
$noticeRoot = Join-Path $destination 'licenses'
[IO.Directory]::CreateDirectory($noticeRoot) | Out-Null
foreach ($name in 'Unicode-Pinyin.txt','Unicode-Pinyin-source.json') {
    [IO.File]::Move((Join-Path $destination "core/licenses/$name"),(Join-Path $noticeRoot $name))
}
Publish-App Search.Mcp (Join-Path $destination 'mcp') '../core/reader/runtime'
Publish-App Search.Cli (Join-Path $destination 'cli') '../core/reader/runtime'
Set-Content -LiteralPath (Join-Path $destination '使用说明.md') -Value $usageSections[0].Trim() -Encoding utf8
$shippedComponents = @($components.components | Select-Object name, version, native, license)
$native = $lock.parser.transport.native
$shippedComponents += [pscustomobject]@{ name = 'zlib'; version = $native.release; native = 'win-x64'; license = $native.license }
[pscustomobject]@{
    phase = $components.phase; sdk = $components.sdk; runtime = $components.runtime; deployment = $deployment
    runtimeVersion = $components.runtimeVersion
    components = $shippedComponents
} | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $destination 'component-manifest.json') -Encoding utf8
Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $workspaceRoot) '_local/SearchTool/tools/dotnet/LICENSE.txt') -Destination (Join-Path $destination 'DOTNET-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $workspaceRoot) '_local/SearchTool/tools/dotnet/ThirdPartyNotices.txt') -Destination (Join-Path $destination 'DOTNET-ThirdPartyNotices.txt')
Copy-Item -LiteralPath (Join-Path $projectRoot 'build\STORAGE-NOTICE.txt') -Destination (Join-Path $destination 'STORAGE-NOTICE.md')
$reader = Join-Path $destination 'core\reader'
$readerManifestPath = Join-Path $reader 'file-manifest.json'
function VerifyReaderManifest {
    AssertOrdinaryAncestors $reader
    if (!(Test-Path -LiteralPath $reader -PathType Container)) { throw 'Reader directory is missing.' }
    $manifestItem = Get-Item -LiteralPath $readerManifestPath -Force
    if ($manifestItem.PSIsContainer -or $manifestItem.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Invalid Reader manifest.' }
    $manifest = Get-Content -Raw -LiteralPath $readerManifestPath | ConvertFrom-Json
    if ($manifest.schema -ne 1 -or $manifest.platform -ne 'windows-x64' -or !$manifest.runtime -or @($manifest.files).Count -eq 0) { throw 'Invalid Reader manifest header.' }
    if ($manifest.launcherCodePage -cne 'UTF-8') { throw 'Build the Reader payload with its UTF-8 Windows launcher before packaging.' }
    $entries = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $manifest.files) {
        $path = [string]$entry.path
        if (!$path -or [IO.Path]::IsPathRooted($path) -or $path.Split([char[]]'\/').Where({ !$_ -or $_ -eq '.' -or $_ -eq '..' }).Count -gt 0) { throw "Invalid Reader path: $path" }
        $path = $path.Replace('/', '\')
        $stored = $entry
        if ($entry.brotli) {
            if ($path -cne 'tika-app-3.3.3.jar' -and !$path.StartsWith('jre\', [StringComparison]::Ordinal)) { throw "Unexpected compressed Reader entry: $path" }
            if ($entry.brotli.PSObject.Properties['codec']) {
                $recipe = switch -CaseSensitive ($path) {
                    'tika-app-3.3.3.jar' { $lock.parser.transport }
                    'jre\lib\modules' { $lock.runtime.moduleTransport }
                    default { throw "Unexpected Reader template path: $path" }
                }
                if ($entry.brotli.codec -cne $recipe.codec -or
                    $entry.brotli.expandedBytes -ne $recipe.decodedBytes -or $entry.brotli.bytes -ne $recipe.compressedBytes -or
                    $entry.brotli.sha256 -cne $recipe.compressedSha256 -or $entry.bytes -ne $recipe.restoredBytes -or
                    $entry.sha256 -cne $recipe.restoredSha256) { throw "Reader parser differs from the locked recipe: $path" }
            }
            $path += '.br'
            $stored = $entry.brotli
        }
        if ($path -eq 'file-manifest.json' -or $entries.ContainsKey($path)) { throw "Duplicate Reader path: $path" }
        $entries.Add($path, [pscustomobject]@{ path = $path; bytes = $stored.bytes; sha256 = $stored.sha256 })
    }
    if (!$entries.ContainsKey('classes\reader-bootstrap.jar')) { throw 'The Reader manifest lacks the Unicode path bootstrap.' }
    $items = @(Get-ChildItem -LiteralPath $reader -Recurse -Force)
    if (@($items | Where-Object { $_.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) }).Count -gt 0) { throw 'Reader contains a linked item.' }
    $files = @($items | Where-Object { !$_.PSIsContainer -and ![StringComparer]::Ordinal.Equals($_.FullName, $readerManifestPath) })
    if ($files.Count -ne $entries.Count) { throw 'Reader file count differs from its manifest.' }
    foreach ($file in $files) {
        $path = [IO.Path]::GetRelativePath($reader, $file.FullName)
        if (!$entries.ContainsKey($path)) { throw "Reader file is not listed: $path" }
        $entry = $entries[$path]
        if (![StringComparer]::Ordinal.Equals(([string]$entry.path).Replace('/', '\'), $path) -or $file.Length -ne $entry.bytes -or
            (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne $entry.sha256) { throw "Reader file differs from its manifest: $path" }
    }
    return $manifest
}
$readerManifest = VerifyReaderManifest
$runtime = Join-Path $reader 'runtime'
$runtimeDirectories = @("host/fxr/$version", "shared/Microsoft.NETCore.App/$version")
foreach ($directory in $runtimeDirectories) {
    $from = Join-Path $env:DOTNET_ROOT $directory
    AssertOrdinaryAncestors $from
    if (!(Test-Path -LiteralPath $from -PathType Container)) { throw "Pinned private .NET runtime missing: $directory" }
    if (@(Get-ChildItem -LiteralPath $from -Recurse -Force | Where-Object { $_.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) }).Count) {
        throw "Private .NET runtime contains a linked item: $directory"
    }
    $to = Join-Path $runtime $directory
    New-Item -ItemType Directory -Path (Split-Path -Parent $to) -Force | Out-Null
    Copy-Item -LiteralPath $from -Destination $to -Recurse
}
Publish-App Search.ReadWorker (Join-Path $reader 'text-worker') '../runtime'
# Both isolated launch modes use the same verified worker payload.
$filterWorker = Join-Path $reader 'ifilter-worker'
if (Test-Path -LiteralPath $filterWorker) { throw 'IFilter worker asset target already exists.' }
Publish-App Search.Worker $filterWorker '../runtime' (Join-Path $buildRoot 'isolated-worker')
foreach ($config in Get-ChildItem -LiteralPath $destination -Recurse -File -Filter '*.runtimeconfig.json') {
    if ((Get-Content -Raw -LiteralPath $config.FullName) -match 'Microsoft\.WindowsDesktop\.App') {
        throw "Helper requires WindowsDesktop: $($config.Name)"
    }
}
AssertOrdinaryAncestors $filterWorker
foreach ($entry in Get-ChildItem -LiteralPath $filterWorker -Recurse -Force) {
    if ($entry.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'IFilter worker assets must not contain links.' }
}
foreach ($requiredWorker in @('Search.Worker.exe', 'Search.Worker.dll', 'Search.Worker.deps.json',
    'Search.Worker.runtimeconfig.json', 'Search.Contracts.dll', 'Search.LocalFiles.dll')) {
    if (!(Test-Path -LiteralPath (Join-Path $filterWorker $requiredWorker) -PathType Leaf)) {
        throw "Worker dependency missing: $requiredWorker"
    }
}
if (!(Test-Path -LiteralPath (Join-Path $reader 'classes\OfflineNetworkGuard.class') -PathType Leaf)) { throw 'Required Reader network guard missing.' }
if (!(Test-Path -LiteralPath (Join-Path $reader 'classes\DocumentWorker$1NodeState.class') -PathType Leaf)) { throw 'Required Reader document helper missing.' }
if (!(Test-Path -LiteralPath (Join-Path $reader 'classes\DocumentWorker$2NodeState.class') -PathType Leaf)) { throw 'Required Reader document helper missing.' }
foreach ($rtfClass in @('RtfExtractor.class', 'RtfExtractor$Sink.class', 'RtfExtractor$LimitReached.class', 'RtfExtractor$TextLimit.class')) {
    if (!(Test-Path -LiteralPath (Join-Path $reader ('classes\' + $rtfClass)) -PathType Leaf)) { throw 'Required RTF reader class missing.' }
}
foreach ($rawClass in @('RawDocumentParts.class','RawDocumentParts$Sink.class','RawDocumentParts$Part.class','RawDocumentParts$LimitReached.class','RawDocumentPartDecoder.class')) {
    if (!(Test-Path -LiteralPath (Join-Path $reader ('classes\' + $rawClass)) -PathType Leaf)) { throw 'Required raw document part reader class missing.' }
}
foreach ($odtClass in @('OdtExtractor.class', 'OdtExtractor$Sink.class', 'OdtExtractor$LimitReached.class', 'OdtExtractor$Stopped.class', 'OdtExtractor$Paragraphs.class')) {
    if (!(Test-Path -LiteralPath (Join-Path $reader ('classes\' + $odtClass)) -PathType Leaf)) { throw 'Required ODT reader class missing.' }
}
foreach ($odsClass in @('OdsExtractor.class', 'OdsExtractor$Sink.class', 'OdsExtractor$LimitReached.class', 'OdsExtractor$Stopped.class', 'OdsExtractor$Cell.class', 'OdsExtractor$Cells.class', 'DocumentWorker$2.class')) {
    if (!(Test-Path -LiteralPath (Join-Path $reader ('classes\' + $odsClass)) -PathType Leaf)) { throw 'Required ODS reader class missing.' }
}
foreach ($epubClass in @('EpubExtractor.class', 'EpubExtractor$Sink.class', 'EpubExtractor$LimitReached.class', 'EpubExtractor$Stopped.class', 'EpubExtractor$Container.class', 'EpubExtractor$Item.class', 'EpubExtractor$PackageItems.class', 'EpubExtractor$Body.class')) {
    if (!(Test-Path -LiteralPath (Join-Path $reader ('classes\' + $epubClass)) -PathType Leaf)) { throw 'Required EPUB reader class missing.' }
}
if (!(Test-Path -LiteralPath (Join-Path $reader 'classes\ArchiveWorker.class') -PathType Leaf)) { throw 'Required archive worker missing.' }
foreach ($required in @('classes\MboxAttachmentWorker.class', 'classes\MboxAttachmentWorker$Inventory.class', 'classes\MboxAttachmentReader.class', 'classes\MboxAttachmentReader$Attachment.class', 'classes\MboxAttachmentReader$Message.class', 'classes\MboxAttachmentReader$Part.class', 'classes\MboxAttachmentReader$Parts.class', 'classes\MboxExtractor$MessageSink.class', 'classes\PstAttachmentReader.class','classes\PstAttachmentReader$Sink.class','classes\PstAttachmentReader$Folder.class','classes\PstAttachmentWorker.class','classes\PstAttachmentWorker$Inventory.class','classes\com\pff\PstPropertyReader$AttachmentStream.class','classes\VisioTextExtractor.class','classes\VisioTextExtractor$Sink.class','classes\VisioTextExtractor$LimitReached.class','classes\VisioTextExtractor$Field.class','classes\VisioTextExtractor$Page.class','classes\VisioTextExtractor$Shape.class','classes\VisioTextExtractor$Structure.class','classes\VisioTextExtractor$Pages.class','classes\VisioTextExtractor$Shapes.class','classes\XlsbRecords.class','classes\XlsbRecords$Sink.class','classes\XlsbRecords$LimitReached.class','classes\XlsbRecords$Values.class','classes\XlsbTextExtractor.class','classes\XlsbTextExtractor$Sink.class','classes\XlsbTextExtractor$Sheet.class','classes\XlsbTextExtractor$Field.class','classes\XlsbTextExtractor$Workbook.class','classes\XlsbTextExtractor$Strings.class','classes\XlsbTextExtractor$Cells.class','classes\OttPackageGuard.class','classes\OttPackageGuard$LimitReached.class','classes\OttPackageGuard$Structure.class','classes\OttPackageGuard$Manifest.class','classes\OttPackageGuard$Content.class','classes\XpsTextExtractor.class','classes\XpsTextExtractor$Sink.class','classes\XpsTextExtractor$LimitReached.class','classes\XpsTextExtractor$Field.class','classes\XpsTextExtractor$Structured.class','classes\XpsTextExtractor$Types.class','classes\XpsTextExtractor$Relationships.class','classes\XpsTextExtractor$References.class','classes\XpsTextExtractor$Glyphs.class','classes\PstRtfBody.class','classes\PstBodyFields$RtfSource.class','classes\com\pff\PstPropertyReader$Binary.class','classes\PstBodyFields.class','classes\PstBodyFields$Sink.class','classes\PstBodyFields$HtmlSource.class','classes\PstContactFields.class','classes\PstContactFields$Sink.class','classes\PstContactFields$Property.class','classes\BoundedPstInput.class','classes\BoundedPstInput$LimitReached.class','classes\com\pff\PstPropertyReader.class','classes\com\pff\PstPropertyReader$Text.class','classes\PstTextExtractor.class','classes\PstTextExtractor$Sink.class','classes\PstTextExtractor$LimitReached.class','classes\PstTextExtractor$Folder.class','classes\PstTextExtractor$Field.class','classes\OggTagExtractor.class','classes\OggTagExtractor$Sink.class','classes\OggTagExtractor$LimitReached.class','classes\VorbisComments.class','classes\VorbisComments$Ending.class','classes\VorbisComments$Field.class','classes\VorbisComments$Result.class','classes\VorbisComments$LimitReached.class','classes\FlacTagExtractor.class','classes\FlacTagExtractor$Sink.class','classes\FlacTagExtractor$LimitReached.class','classes\MediaTagExtractor.class','classes\MediaTagExtractor$Sink.class','classes\MediaTagExtractor$Field.class','classes\MediaTagExtractor$Box.class','classes\MediaTagExtractor$LimitReached.class','classes\AudioTagExtractor.class','classes\AudioTagExtractor$Sink.class','classes\AudioTagExtractor$Field.class','classes\AudioTagExtractor$LimitReached.class','classes\XmpMetadataFields.class', 'classes\XmpMetadataFields$Budget.class', 'classes\PdfFormText.class','classes\PdfFormText$Sink.class','classes\PdfAnnotationText.class', 'classes\PdfAnnotationText$Sink.class', 'classes\ImageMetadataExtractor.class','classes\ImageMetadataExtractor$Sink.class','classes\ImageMetadataExtractor$LimitReached.class','classes\MboxExtractor.class', 'classes\MboxExtractor$Sink.class', 'classes\MboxExtractor$Block.class', 'classes\MboxExtractor$LimitReached.class', 'classes\MboxExtractor$InvalidMailbox.class', 'classes\RarArchiveWorker.class', 'classes\RarArchiveWorker$VerifiedOutput.class', 'classes\RarArchiveStructure.class', 'classes\SevenZArchiveWorker.class', 'classes\SingleStreamArchiveWorker.class', 'classes\GzipArchiveWorker.class', 'classes\GzipArchiveWorker$Header.class', 'classes\TarExtendedHeaders.class', 'classes\DocxTextBoxExtractor.class','classes\DocxTextBoxExtractor$Sink.class','classes\PresentationPackageKinds.class','classes\CompressedTarSource.class','classes\CompressedTarSource$BoundedInput.class','classes\TarArchiveWorker.class', 'classes\TarArchiveWorker$Entry.class', 'classes\TarArchiveWorker$Listing.class', 'classes\OdsCommentExtractor.class', 'classes\OdsCommentExtractor$Sink.class', 'classes\OdsCommentExtractor$LimitReached.class', 'classes\OdsCommentExtractor$Stopped.class', 'classes\OdsCommentExtractor$Fragment.class', 'classes\OdsCommentExtractor$Comment.class', 'classes\OdsCommentExtractor$Located.class', 'classes\OdsCommentExtractor$Comments.class', 'classes\OdtSupplementExtractor$TableState.class','classes\OdtSupplementExtractor.class', 'classes\OdtSupplementExtractor$Sink.class', 'classes\OdtSupplementExtractor$LimitReached.class', 'classes\OdtSupplementExtractor$Stopped.class', 'classes\OdtSupplementExtractor$Fragment.class', 'classes\OdtSupplementExtractor$Story.class', 'classes\OdtSupplementExtractor$Stories.class', 'classes\OdpNotesExtractor$ListContainer.class','classes\OdpNotesExtractor.class', 'classes\OdpNotesExtractor$Sink.class', 'classes\OdpNotesExtractor$Notes.class', 'classes\OdpNotesExtractor$Stopped.class', 'classes\OdpNotesExtractor$LimitReached.class', 'classes\LegacyDocNoteExtractor.class', 'classes\LegacyDocNoteExtractor$Sink.class', 'classes\LegacyDocNoteExtractor$Note.class', 'classes\LegacyDocNoteExtractor$Selection.class', 'classes\LegacyDocStoryExtractor.class', 'classes\LegacyDocStoryExtractor$Sink.class', 'classes\LegacyDocStoryExtractor$Story.class', 'classes\LegacyDocStoryExtractor$Selection.class', 'classes\LegacyPptCommentExtractor.class', 'classes\LegacyPptCommentExtractor$Sink.class', 'classes\PptxCommentExtractor.class', 'classes\PptxCommentExtractor$Sink.class', 'classes\DocxCommentExtractor.class', 'classes\DocxCommentExtractor$Sink.class', 'classes\SpreadsheetCommentExtractor.class', 'classes\SpreadsheetCommentExtractor$Sink.class', 'classes\PptxNotesExtractor.class', 'classes\PptxNotesExtractor$Sink.class', 'classes\DocxStoryExtractor.class', 'classes\DocxStoryExtractor$Sink.class', 'jre\bin\java.exe', 'jre\bin\javaw.exe', 'jre\legal\java.base\LICENSE', 'classes\DocumentWorker.class', 'classes\VisualPreviewWorker.class', 'classes\BoundedPdfInput.class', 'classes\GuardedZipSource.class', 'classes\ZipReadChannel.class', 'classes\DocumentWorker$1.class', 'classes\DocumentWorker$LimitReached.class', 'classes\DocumentWorker$BoundedPageWriter.class', 'classes\VisualPreviewWorker$1.class', 'classes\VisualPreviewWorker$PageImage.class', 'classes\VisualPreviewWorker$PngLimit.class', 'classes\VisualPreviewWorker$PreviewFailure.class', 'tika-app-3.3.3.jar', 'licenses\TEMURIN-NOTICE.txt', 'licenses\TIKA-LICENSE', 'licenses\TIKA-NOTICE')) {
    if (!(Test-Path -LiteralPath (Join-Path $reader $required) -PathType Leaf)) { throw "Required Reader file missing: $required" }
}
Copy-Item -LiteralPath (Join-Path $reader 'licenses\TIKA-LICENSE') -Destination (Join-Path $destination 'mcp\APACHE-2.0-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $projectRoot 'build\MCP-NOTICE.txt') -Destination (Join-Path $destination 'mcp\MCP-NOTICE.md')
Copy-Item -LiteralPath (Join-Path $projectRoot 'build\MCP-MIT-LICENSE.txt') -Destination (Join-Path $destination 'mcp\MIT-LICENSE.txt')
$parserHash = [string]$lock.parser.sha512
$parserPath = Join-Path $reader 'tika-app-3.3.3.jar'
if ($parserHash -notmatch '^[0-9a-fA-F]{128}$' -or (Get-FileHash -LiteralPath $parserPath -Algorithm SHA512).Hash -ne $parserHash) {
    throw 'Reader parser does not match the local component lock.'
}
$packedAssets = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
foreach ($symbol in Get-ChildItem -LiteralPath $destination -Recurse -File -Filter 'Search.*.pdb') {
    Remove-Item -LiteralPath $symbol.FullName
}
$transport = Join-Path $buildRoot 'parser-transport'
$modulePath = Join-Path $reader 'jre/lib/modules'
$recipe = & (Join-Path $projectRoot 'reader-worker/build-parser-transport.ps1') -SourceJar $parserPath -SourceModules $modulePath `
    -OutputDirectory $transport -DotnetPath $sdk -PackageSource $feed
$null = New-Item -ItemType Directory -Path (Join-Path $reader 'codec') -ErrorAction Stop
[IO.File]::Move((Join-Path $transport 'zlib1.dll'), (Join-Path $reader 'codec/zlib1.dll'))
[IO.File]::Move((Join-Path $transport 'ZLIB-LICENSE'), (Join-Path $reader 'licenses/ZLIB-LICENSE'))
foreach ($relative in 'tika-app-3.3.3.jar', 'jre/lib/modules') {
    if ($relative -eq 'jre/lib/modules') { $recipe = $lock.runtime.moduleTransport }
    $asset = Join-Path $reader $relative
    $packed = "$asset.br"
    [IO.File]::Move((Join-Path $transport ([IO.Path]::GetFileName($packed))), $packed)
    $packedAssets.Add($packed, [pscustomobject]@{
        path = $relative; bytes = $recipe.restoredBytes; sha256 = $recipe.restoredSha256
        brotli = @{ bytes = $recipe.compressedBytes; sha256 = $recipe.compressedSha256
            codec = $recipe.codec; expandedBytes = $recipe.decodedBytes }
    })
    Remove-Item -LiteralPath $asset
}
foreach ($name in @('component-lock.json', 'temurin-source.json', 'READER-NOTICE.md')) {
    AssertOrdinaryAncestors $reader
    $file = Join-Path $reader $name
    if (Test-Path -LiteralPath $file) {
        $item = Get-Item -LiteralPath $file -Force
        if ($item.PSIsContainer -or $item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Invalid Reader metadata file: $name" }
        Remove-Item -LiteralPath $file
    }
}
AssertOrdinaryAncestors $reader
$manifestItem = Get-Item -LiteralPath $readerManifestPath -Force
if ($manifestItem.PSIsContainer -or $manifestItem.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Invalid Reader manifest.' }
if ($signer) {
    $appHosts = @('core/Search.CoreHost.exe', 'cli/Search.Cli.exe', 'mcp/Search.Mcp.exe',
        'core/reader/ifilter-worker/Search.Worker.exe', 'core/reader/text-worker/Search.ReadWorker.exe')
    Set-NativeReleaseSignature @($appHosts | ForEach-Object { Join-Path $destination $_ }) $signer
}
$readerFiles = @(Get-ChildItem -LiteralPath $reader -Recurse -File -Force | Where-Object { ![StringComparer]::Ordinal.Equals($_.FullName, $readerManifestPath) } | Sort-Object FullName | ForEach-Object {
    if ($packedAssets.ContainsKey($_.FullName)) { $packedAssets[$_.FullName] }
    else { [pscustomobject]@{ path = [IO.Path]::GetRelativePath($reader, $_.FullName).Replace('\','/'); bytes = $_.Length; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() } }
})
[pscustomobject]@{ schema = 1; platform = 'windows-x64'; runtime = $readerManifest.runtime; launcherCodePage = $readerManifest.launcherCodePage; files = $readerFiles } |
    ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $readerManifestPath -Encoding utf8
$null = VerifyReaderManifest
$packageManifest = Join-Path $destination 'file-manifest.json'
$hashes = Get-ChildItem -LiteralPath $destination -Recurse -File -Force | Where-Object { ![StringComparer]::Ordinal.Equals($_.FullName, $packageManifest) } | ForEach-Object {
    [pscustomobject]@{ path = [System.IO.Path]::GetRelativePath($destination, $_.FullName); sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash; bytes = $_.Length }
}
$hashes | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $packageManifest -Encoding utf8
& (Join-Path $PSScriptRoot 'verify-package.ps1') -PackageDirectory $destination
Write-Output $destination
