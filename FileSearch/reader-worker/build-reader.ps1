#Requires -Version 7.0
param([string]$OutputDirectory = '')
$ErrorActionPreference = 'Stop'
$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$toolRoot = Join-Path (Split-Path -Parent $projectRoot) '_local/SearchTool/tools/reader-production'
$preparedPayload = Join-Path $toolRoot 'payload'
$payload = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { $preparedPayload }
$lock = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'component-lock.json') | ConvertFrom-Json
if ($OutputDirectory) {
    if ([string]::Equals($payload, $preparedPayload, [StringComparison]::OrdinalIgnoreCase) -or
        (Test-Path -LiteralPath $payload)) { throw 'Choose a new Reader output directory.' }
    for ($parent = [IO.DirectoryInfo]::new($payload).Parent; $parent; $parent = $parent.Parent) {
        if ($parent.Exists -and $parent.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw 'Reader output must not pass through a link.'
        }
    }
}
New-Item -ItemType Directory -Force $toolRoot, $payload | Out-Null
$jar = Join-Path $preparedPayload 'tika-app-3.3.3.jar'
if (!(Test-Path -LiteralPath $jar -PathType Leaf) -or
    (Get-FileHash -LiteralPath $jar -Algorithm SHA512).Hash -ne $lock.parser.sha512) { throw 'Locked Tika parser JAR is missing or differs.' }
if ($OutputDirectory) {
    Copy-Item -LiteralPath $jar -Destination (Join-Path $payload 'tika-app-3.3.3.jar')
    $jar = Join-Path $payload 'tika-app-3.3.3.jar'
}
$jdkZip = Join-Path $toolRoot 'jdk.zip'
if (!(Test-Path -LiteralPath $jdkZip)) { throw 'Reader JDK archive is missing from the local tool directory.' }
if ((Get-FileHash -LiteralPath $jdkZip -Algorithm SHA256).Hash -ne $lock.runtime.sha256) { throw 'Temurin SHA256 mismatch' }
$jdkParent = Join-Path $toolRoot 'jdk-expanded'
$jdk = Join-Path $jdkParent $lock.runtime.directory
if (!(Test-Path -LiteralPath (Join-Path $jdk 'bin/jlink.exe'))) { Expand-Archive -LiteralPath $jdkZip -DestinationPath $jdkParent }
$runtime = Join-Path $payload 'jre'
$java = Join-Path $runtime 'bin/java.exe'
$hasCharsets = $false
if (Test-Path -LiteralPath $java -PathType Leaf) {
    $modules = @(& $java --list-modules)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect existing Reader runtime.' }
    $hasCharsets = @($modules | Where-Object { $_ -match '^jdk\.charsets@' }).Count -eq 1
}
if (!$hasCharsets) {
    $runtimeBuildParent = Join-Path $toolRoot 'runtime-builds'
    New-Item -ItemType Directory -Force $runtimeBuildParent | Out-Null
    $runtimeBuild = Join-Path $runtimeBuildParent ([Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $runtimeBuild -ErrorAction Stop | Out-Null
    $stagedRuntime = Join-Path $runtimeBuild 'jre'
    & (Join-Path $jdk 'bin/jlink.exe') --add-modules java.base,java.desktop,java.xml,java.logging,java.management,jdk.unsupported,jdk.charsets,java.naming,java.security.jgss --compress=zip-9 --strip-debug --no-header-files --no-man-pages --output $stagedRuntime
    if ($LASTEXITCODE -ne 0) { throw 'jlink failed; staged runtime retained.' }
    if (!(Test-Path -LiteralPath (Join-Path $stagedRuntime 'bin/javaw.exe') -PathType Leaf)) { throw 'Staged runtime lacks javaw.exe.' }
    $stagedModules = @(& (Join-Path $stagedRuntime 'bin/java.exe') --list-modules)
    if ($LASTEXITCODE -ne 0 -or @($stagedModules | Where-Object { $_ -match '^jdk\.charsets@' }).Count -ne 1) { throw 'Staged runtime lacks required charsets.' }
    $previousRuntime = Join-Path $runtimeBuild 'previous-jre'
    $hadRuntime = Test-Path -LiteralPath $runtime
    if ($hadRuntime) { Move-Item -LiteralPath $runtime -Destination $previousRuntime -ErrorAction Stop }
    try { Move-Item -LiteralPath $stagedRuntime -Destination $runtime -ErrorAction Stop }
    catch {
        if ($hadRuntime -and !(Test-Path -LiteralPath $runtime)) { Move-Item -LiteralPath $previousRuntime -Destination $runtime -ErrorAction Stop }
        throw
    }
}
if (!(Test-Path -LiteralPath (Join-Path $runtime 'bin/javaw.exe') -PathType Leaf)) { throw 'Reader runtime lacks javaw.exe; restore a complete local runtime before running this script again.' }
# Compile in a fresh directory; never mix old inner classes with new output.
# Retain the previous classes outside the payload for an explicit recovery decision.
$buildParent = Join-Path $toolRoot 'class-builds'
New-Item -ItemType Directory -Force $buildParent | Out-Null
$buildRoot = Join-Path $buildParent ([Guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $buildRoot) { throw 'Reader class build directory already exists.' }
New-Item -ItemType Directory -Path $buildRoot -ErrorAction Stop | Out-Null
$stagedClasses = Join-Path $buildRoot 'classes'
New-Item -ItemType Directory -Path $stagedClasses -ErrorAction Stop | Out-Null
$sources = @(
    'src/documents/BoundedPdfInput.java'
    'src/archives/GuardedZipSource.java'
    'src/archives/ZipReadChannel.java'
    'src/office/LegacyXlsProtection.java'
    'src/office/LegacyXlsExtractor.java'
    'src/office/LegacyBiff5Formats.java'
    'src/office/LegacyBiff5Extractor.java'
    'src/office/LegacyDocProtection.java'
    'src/office/LegacyDocExtractor.java'
    'src/office/LegacyDocStoryExtractor.java'
    'src/office/LegacyDocNoteExtractor.java'
    'src/office/LegacyPptProtection.java'
    'src/office/LegacyPptExtractor.java'
    'src/office/LegacyPptCommentExtractor.java'
    'src/documents/RtfExtractor.java'
    'src/opendocument/OdtExtractor.java'
    'src/opendocument/OdtSupplementExtractor.java'
    'src/opendocument/OdpNotesExtractor.java'
    'src/opendocument/OdsExtractor.java'
    'src/opendocument/OdsCommentExtractor.java'
    'src/documents/EpubExtractor.java'
    'src/mail/BoundedPstInput.java'
    'src/mail/PstPropertyReader.java'
    'src/mail/PstAttachmentReader.java'
    'src/mail/PstAttachmentWorker.java'
    'src/office/VisioTextExtractor.java'
    'src/office/XlsbRecords.java'
    'src/office/XlsbTextExtractor.java'
    'src/opendocument/OttPackageGuard.java'
    'src/documents/XpsTextExtractor.java'
    'src/mail/PstRtfBody.java'
    'src/mail/PstBodyFields.java'
    'src/mail/PstContactFields.java'
    'src/mail/PstTextExtractor.java'
    'src/media/OggTagExtractor.java'
    'src/media/VorbisComments.java'
    'src/media/FlacTagExtractor.java'
    'src/media/MediaTagExtractor.java'
    'src/media/AudioTagExtractor.java'
    'src/media/XmpMetadataFields.java'
    'src/documents/PdfAnnotationText.java'
    'src/documents/PdfFormText.java'
    'src/media/ImageMetadataExtractor.java'
    'src/mail/MboxAttachmentReader.java'
    'src/mail/MboxAttachmentWorker.java'
    'src/mail/MboxExtractor.java'
    'src/mail/MailExtractor.java'
    'src/mail/MsgExtractor.java'
    'src/mail/MsgAttachmentReader.java'
    'src/mail/MailAttachmentWorker.java'
    'src/archives/ArchiveWorker.java'
    'src/archives/TarArchiveWorker.java'
    'src/office/DocxTextBoxExtractor.java'
    'src/office/PresentationPackageKinds.java'
    'src/archives/CompressedTarSource.java'
    'src/archives/SingleStreamArchiveWorker.java'
    'src/archives/GzipArchiveWorker.java'
    'src/archives/SevenZArchiveWorker.java'
    'src/archives/RarArchiveWorker.java'
    'src/archives/RarArchiveStructure.java'
    'src/archives/TarExtendedHeaders.java'
    'src/runtime/OfflineNetworkGuard.java'
    'src/office/DocxStoryExtractor.java'
    'src/office/DocxCommentExtractor.java'
    'src/office/PptxNotesExtractor.java'
    'src/office/PptxCommentExtractor.java'
    'src/office/SpreadsheetCommentExtractor.java'
    'src/runtime/DocumentWorker.java'
    'src/runtime/VisualPreviewWorker.java'
    'src/runtime/RawDocumentParts.java'
    'src/runtime/RawDocumentPartDecoder.java'
    'src/runtime/ReaderBootstrap.java'
) | ForEach-Object { Join-Path $PSScriptRoot $_ }
& (Join-Path $jdk 'bin/javac.exe') -proc:none -encoding UTF-8 -cp $jar -d $stagedClasses $sources
if ($LASTEXITCODE -ne 0) { throw 'Document worker compilation failed; staged output was retained.' }
$bootstrap = Join-Path $stagedClasses 'reader-bootstrap.jar'
# Only the trusted launcher and offline guard are placed on the JVM bootstrap classpath.
& (Join-Path $jdk 'bin/jar.exe') --create --file $bootstrap --no-manifest --date=2020-01-01T00:00:00Z -C $stagedClasses ReaderBootstrap.class -C $stagedClasses OfflineNetworkGuard.class
if ($LASTEXITCODE -ne 0) { throw 'Reader bootstrap packaging failed; staged output was retained.' }
$requiredClasses = @('OdsCommentExtractor.class','OdsCommentExtractor$Sink.class','OdsCommentExtractor$LimitReached.class','OdsCommentExtractor$Stopped.class','OdsCommentExtractor$Fragment.class','OdsCommentExtractor$Comment.class','OdsCommentExtractor$Located.class','OdsCommentExtractor$Comments.class','OdtSupplementExtractor$TableState.class','OdtSupplementExtractor.class','OdtSupplementExtractor$Sink.class','OdtSupplementExtractor$LimitReached.class','OdtSupplementExtractor$Stopped.class','OdtSupplementExtractor$Fragment.class','OdtSupplementExtractor$Story.class','OdtSupplementExtractor$Stories.class','OdpNotesExtractor$ListContainer.class','OdpNotesExtractor.class','OdpNotesExtractor$Sink.class','OdpNotesExtractor$Notes.class','OdpNotesExtractor$Stopped.class','OdpNotesExtractor$LimitReached.class','BoundedPdfInput.class','GuardedZipSource.class','ZipReadChannel.class','LegacyXlsProtection.class','LegacyXlsExtractor.class','LegacyXlsExtractor$Sink.class','LegacyBiff5Formats.class','LegacyBiff5Extractor.class','LegacyBiff5Formats$Style.class','LegacyBiff5Extractor$Sink.class','LegacyBiff5Extractor$PositionInput.class','LegacyDocProtection.class','UnsupportedLegacyWordException.class','LegacyDocExtractor.class','LegacyDocExtractor$Sink.class','LegacyDocExtractor$FieldState.class','LegacyDocNoteExtractor.class','LegacyDocNoteExtractor$Sink.class','LegacyDocNoteExtractor$Note.class','LegacyDocNoteExtractor$Selection.class','LegacyDocStoryExtractor.class','LegacyDocStoryExtractor$Sink.class','LegacyDocStoryExtractor$Story.class','LegacyDocStoryExtractor$Selection.class','LegacyPptProtection.class','LegacyPptExtractor.class','LegacyPptExtractor$Sink.class','LegacyPptCommentExtractor.class','LegacyPptCommentExtractor$Sink.class','LegacyPptExtractor$State.class','LegacyPptExtractor$LimitReached.class','DocumentWorker.class','DocumentWorker$1.class','DocumentWorker$LimitReached.class','DocumentWorker$BoundedPageWriter.class','VisualPreviewWorker.class','VisualPreviewWorker$1.class','VisualPreviewWorker$PageImage.class','VisualPreviewWorker$PreviewFailure.class')
$requiredClasses += 'OfflineNetworkGuard.class'
$requiredClasses += 'RawDocumentParts.class','RawDocumentParts$Sink.class','RawDocumentParts$Part.class','RawDocumentParts$LimitReached.class','RawDocumentPartDecoder.class'
$requiredClasses += @('DocxStoryExtractor.class', 'DocxStoryExtractor$Sink.class')
$requiredClasses += @('DocxCommentExtractor.class', 'DocxCommentExtractor$Sink.class')
$requiredClasses += @('PptxNotesExtractor.class', 'PptxNotesExtractor$Sink.class')
$requiredClasses += @('PptxCommentExtractor.class', 'PptxCommentExtractor$Sink.class')
$requiredClasses += @('SpreadsheetCommentExtractor.class', 'SpreadsheetCommentExtractor$Sink.class')
$requiredClasses += @('RtfExtractor.class', 'RtfExtractor$Sink.class', 'RtfExtractor$LimitReached.class', 'RtfExtractor$TextLimit.class')
$requiredClasses += @('OdtExtractor.class', 'OdtExtractor$Sink.class', 'OdtExtractor$LimitReached.class', 'OdtExtractor$Stopped.class', 'OdtExtractor$Paragraphs.class')
$requiredClasses += @('OdsExtractor.class', 'OdsExtractor$Sink.class', 'OdsExtractor$LimitReached.class', 'OdsExtractor$Stopped.class', 'OdsExtractor$Cell.class', 'OdsExtractor$Cells.class', 'DocumentWorker$2.class')
$requiredClasses += @('EpubExtractor$Chapter.class','EpubExtractor.class', 'EpubExtractor$Sink.class', 'EpubExtractor$LimitReached.class', 'EpubExtractor$Stopped.class', 'EpubExtractor$Container.class', 'EpubExtractor$Item.class', 'EpubExtractor$PackageItems.class', 'EpubExtractor$Body.class')
$requiredClasses += @('MailExtractor.class', 'MailExtractor$Sink.class', 'MailExtractor$PlainMessage.class', 'MailExtractor$Part.class', 'MailExtractor$Header.class')
$requiredClasses += @('MsgExtractor.class', 'MsgExtractor$Sink.class')
$requiredClasses += @('MsgAttachmentReader.class', 'MsgAttachmentReader$Sink.class')
$requiredClasses += @('MailAttachmentWorker.class', 'MailAttachmentWorker$Part.class', 'MailAttachmentWorker$Attachments.class')
$requiredClasses += 'PstAttachmentReader.class','PstAttachmentReader$Sink.class','PstAttachmentReader$Folder.class','PstAttachmentWorker.class','PstAttachmentWorker$Inventory.class','com/pff/PstPropertyReader$AttachmentStream.class'
$requiredClasses += 'VisioTextExtractor.class','VisioTextExtractor$Sink.class','VisioTextExtractor$LimitReached.class','VisioTextExtractor$Field.class','VisioTextExtractor$Page.class','VisioTextExtractor$Shape.class','VisioTextExtractor$Structure.class','VisioTextExtractor$Pages.class','VisioTextExtractor$Shapes.class'
$requiredClasses += 'XlsbRecords.class','XlsbRecords$Sink.class','XlsbRecords$LimitReached.class','XlsbRecords$Values.class','XlsbTextExtractor.class','XlsbTextExtractor$Sink.class','XlsbTextExtractor$Sheet.class','XlsbTextExtractor$Field.class','XlsbTextExtractor$Workbook.class','XlsbTextExtractor$Strings.class','XlsbTextExtractor$Cells.class'
$requiredClasses += 'OttPackageGuard.class','OttPackageGuard$LimitReached.class','OttPackageGuard$Structure.class','OttPackageGuard$Manifest.class','OttPackageGuard$Content.class'
$requiredClasses += 'XpsTextExtractor.class','XpsTextExtractor$Sink.class','XpsTextExtractor$LimitReached.class','XpsTextExtractor$Field.class','XpsTextExtractor$Structured.class','XpsTextExtractor$Types.class','XpsTextExtractor$Relationships.class','XpsTextExtractor$References.class','XpsTextExtractor$Glyphs.class'
$requiredClasses += 'PstRtfBody.class','PstBodyFields$RtfSource.class','com/pff/PstPropertyReader$Binary.class'
$requiredClasses += 'PstBodyFields.class','PstBodyFields$Sink.class','PstBodyFields$HtmlSource.class'
$requiredClasses += 'PstContactFields.class','PstContactFields$Sink.class','PstContactFields$Property.class'
$requiredClasses += 'BoundedPstInput.class','BoundedPstInput$LimitReached.class','com/pff/PstPropertyReader.class','com/pff/PstPropertyReader$Text.class','PstTextExtractor.class','PstTextExtractor$Sink.class','PstTextExtractor$LimitReached.class','PstTextExtractor$Folder.class','PstTextExtractor$Field.class'
$requiredClasses += 'OggTagExtractor.class','OggTagExtractor$Sink.class','OggTagExtractor$LimitReached.class'
$requiredClasses += 'VorbisComments.class','VorbisComments$Ending.class','VorbisComments$Field.class','VorbisComments$Result.class','VorbisComments$LimitReached.class','FlacTagExtractor.class','FlacTagExtractor$Sink.class','FlacTagExtractor$LimitReached.class'
$requiredClasses += 'MediaTagExtractor.class','MediaTagExtractor$Sink.class','MediaTagExtractor$Field.class','MediaTagExtractor$Box.class','MediaTagExtractor$LimitReached.class'
$requiredClasses += 'AudioTagExtractor.class','AudioTagExtractor$Sink.class','AudioTagExtractor$Field.class','AudioTagExtractor$LimitReached.class'
$requiredClasses += 'XmpMetadataFields.class','XmpMetadataFields$Budget.class','PdfFormText.class','PdfFormText$Sink.class','PdfAnnotationText.class','PdfAnnotationText$Sink.class','ImageMetadataExtractor.class','ImageMetadataExtractor$Sink.class','ImageMetadataExtractor$LimitReached.class'
$requiredClasses += 'MboxExtractor.class','MboxExtractor$Sink.class','MboxExtractor$MessageSink.class','MboxAttachmentReader.class','MboxAttachmentReader$Attachment.class','MboxAttachmentReader$Message.class','MboxAttachmentReader$Part.class','MboxAttachmentReader$Parts.class','MboxAttachmentWorker.class','MboxAttachmentWorker$Inventory.class','MboxExtractor$Block.class','MboxExtractor$LimitReached.class','MboxExtractor$InvalidMailbox.class','ArchiveWorker.class','TarExtendedHeaders.class','SevenZArchiveWorker.class','RarArchiveWorker.class','RarArchiveWorker$VerifiedOutput.class','RarArchiveStructure.class','SingleStreamArchiveWorker.class','GzipArchiveWorker.class','GzipArchiveWorker$Header.class','DocxTextBoxExtractor.class','DocxTextBoxExtractor$Sink.class','PresentationPackageKinds.class','CompressedTarSource.class','CompressedTarSource$BoundedInput.class','TarArchiveWorker.class','TarArchiveWorker$Entry.class','TarArchiveWorker$Listing.class'
$requiredClasses += 'DocumentWorker$1NodeState.class'
$requiredClasses += 'DocumentWorker$2NodeState.class'
foreach ($name in $requiredClasses) {
    if (!(Test-Path -LiteralPath (Join-Path $stagedClasses $name) -PathType Leaf)) { throw "Compiled Reader class missing: $name" }
}
$classes = Join-Path $payload 'classes'
$previousClasses = Join-Path $buildRoot 'previous-classes'
$manifest = Join-Path $payload 'file-manifest.json'

# The Windows JDK launcher uses the process code page before Java starts. Derive this
# bundled copy from the locked archive so Unicode paths work without a locale change.
if (!('ReaderLauncherManifest' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'ReaderLauncherManifest.cs')
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$stagedLauncher = Join-Path $buildRoot 'javaw.exe'
$vendorArchive = [IO.Compression.ZipFile]::OpenRead($jdkZip)
try {
    $entry = $vendorArchive.GetEntry("$($lock.runtime.directory)/bin/javaw.exe")
    if (!$entry) { throw 'The locked Temurin archive does not contain its windowless launcher.' }
    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $stagedLauncher)
} finally { $vendorArchive.Dispose() }
[ReaderLauncherManifest]::SetUtf8($stagedLauncher)

# Invalidate the old manifest before changing the payload. Retain it for recovery.
if (Test-Path -LiteralPath $manifest) { Move-Item -LiteralPath $manifest -Destination (Join-Path $buildRoot 'previous-manifest.json') -ErrorAction Stop }
$hadPrevious = Test-Path -LiteralPath $classes
if ($hadPrevious) { Move-Item -LiteralPath $classes -Destination $previousClasses -ErrorAction Stop }
try { Move-Item -LiteralPath $stagedClasses -Destination $classes -ErrorAction Stop }
catch {
    if ($hadPrevious -and !(Test-Path -LiteralPath $classes)) {
        try { Move-Item -LiteralPath $previousClasses -Destination $classes -ErrorAction Stop }
        catch { throw "Reader classes replacement failed and rollback failed; retained previous output: $previousClasses" }
    }
    throw
}
[IO.File]::Replace($stagedLauncher, (Join-Path $runtime 'bin/javaw.exe'), (Join-Path $buildRoot 'previous-javaw.exe'))
$notices = Join-Path $payload 'licenses'
New-Item -ItemType Directory -Force $notices | Out-Null
Copy-Item -LiteralPath (Join-Path $jdk 'NOTICE') -Destination (Join-Path $notices 'TEMURIN-NOTICE.txt') -Force
$archive = [System.IO.Compression.ZipFile]::OpenRead($jar)
try {
    foreach ($entry in $archive.Entries) {
        if ($entry.FullName -match '^META-INF/(LICENSE|NOTICE)(\..*)?$') {
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $notices ('TIKA-' + $entry.Name)), $true)
        }
    }
} finally { $archive.Dispose() }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'component-lock.json') -Destination (Join-Path $payload 'component-lock.json') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination (Join-Path $payload 'READER-NOTICE.md') -Force
$files = @(Get-ChildItem -LiteralPath $payload -Recurse -File | Where-Object Name -ne 'file-manifest.json' | Sort-Object FullName | ForEach-Object {
    [pscustomobject]@{ path = [IO.Path]::GetRelativePath($payload, $_.FullName).Replace('\','/'); bytes = $_.Length; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
})
$newManifest = Join-Path $buildRoot 'new-manifest.json'
[pscustomobject]@{ schema = 1; platform = 'windows-x64'; runtime = $lock.runtime.release; launcherCodePage = 'UTF-8'; components = $lock; files = $files } |
    ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $newManifest -Encoding utf8
Move-Item -LiteralPath $newManifest -Destination $manifest -ErrorAction Stop
Write-Output ('Reader payload ready: ' + $payload)
