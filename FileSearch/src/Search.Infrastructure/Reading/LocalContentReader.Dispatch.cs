using Search.Application;
using Search.Contracts;
using Search.Infrastructure.Files;
using Search.Infrastructure.WindowsSandbox;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase) { ".doc", ".dot", ".docx", ".docm", ".dotx", ".dotm", ".xlsx", ".xlsm", ".xltx", ".xltm", ".xlsb", ".xls", ".xlt", ".ppt", ".pot", ".pps", ".pptx", ".pptm", ".potx", ".potm", ".ppsx", ".ppsm", ".pdf", ".rtf", ".odt", ".ott", ".odp", ".ods", ".epub", ".eml", ".msg", ".mbox", ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".gif", ".bmp", ".flac", ".pst", ".xps", ".vsdx" };
    private static bool IsDocumentExtension(string extension) =>
        DocumentExtensions.Contains(extension) || AudioTagReadProtocol.IsExtension(extension) ||
        MediaTagReadProtocol.IsExtension(extension) || OggTagReadProtocol.IsExtension(extension);
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    { "", ".txt", ".text", ".lst", ".log", ".csv", ".tsv", ".ics", ".vcf", ".md", ".markdown", ".json", ".jsonl", ".ndjson", ".xml", ".svg", ".html", ".htm", ".ini", ".yaml", ".yml", ".srt", ".vtt", ".sql", ".cs", ".js", ".ts", ".py", ".css", ".config",
      ".java", ".c", ".h", ".cpp", ".hpp", ".cc", ".cxx", ".hxx", ".go", ".rs", ".ps1", ".bat", ".cmd", ".sh", ".toml", ".properties",
      ".jsx", ".tsx", ".vue", ".svelte", ".cshtml", ".razor",
      ".rst", ".adoc", ".tex", ".kt", ".kts", ".swift", ".rb", ".php", ".r", ".gradle", ".psm1", ".psd1", ".vbs", ".lua", ".pl", ".reg",
      ".cfg", ".conf", ".env", ".editorconfig", ".gitignore", ".gitattributes", ".dockerignore", ".resx", ".resw", ".sln", ".slnx", ".csproj", ".vbproj", ".fsproj", ".props", ".targets", ".xaml", ".manifest", ".diff", ".patch" };

    public string ValidateLocalPath(string path) => LocalSourcePathPolicy.ValidateEnumerated(path);
    public bool SupportsAsciiOnlyObservation => true;
    public bool SupportsRawDocumentParts => true;

    public Task<ContentReadSession> OpenAsync(string path, CancellationToken cancellationToken) =>
        OpenCoreAsync(path, null, prepareObservation: false, cancellationToken);

    public Task<ContentReadSession> OpenDeferredAsync(string path, CancellationToken cancellationToken) =>
        OpenCoreAsync(path, null, prepareObservation: true, cancellationToken);

    public Task<ContentReadSession> OpenObservedAsync(string path, TextSourceObservation previous, CancellationToken cancellationToken) =>
        OpenObservedCoreAsync(path, previous, DeferredTextContract.Format, default, cancellationToken);

    public Task<ContentReadSession> OpenObservedAsync(string path, TextSourceObservation previous, int observationFormat, CancellationToken cancellationToken) =>
        OpenObservedCoreAsync(path, previous, observationFormat, default, cancellationToken);

    private Task<ContentReadSession> OpenObservedCoreAsync(string path, TextSourceObservation previous, int observationFormat,
        TextReadOptions options, CancellationToken token)
    {
        DeferredTextContract.ValidateSource(previous);
        if (observationFormat == DeferredTextContract.Format)
            return OpenCoreAsync(path, previous, prepareObservation: true, token, options: options);
        if (observationFormat != DeferredTextContract.AsciiOnlyFormat || options.Encoding != TextFileEncoding.Automatic || previous.PrefixBytes != 65536 ||
            !StringComparer.Ordinal.Equals(previous.Encoding, DeferredTextContract.AsciiOnlyObservation))
            throw new ArgumentException("按需检查记录无效，请重新扫描。");
        return OpenCoreAsync(path, previous, prepareObservation: true, token, asciiObservation: true, options: options);
    }

    public Task<ContentReadSession> OpenAsync(string path, TextReadOptions options, CancellationToken token,
        bool defer = false, TextSourceObservation? previous = null, int observationFormat = DeferredTextContract.Format)
    {
        if (!Enum.IsDefined(options.Encoding) || !Enum.IsDefined(options.LineEndings) || !Enum.IsDefined(options.CompressedDocumentMode) || options.CompressedDocumentMode == CompressedDocumentReadMode.Deep) throw new ArgumentOutOfRangeException(nameof(options));
        return previous is null ? OpenCoreAsync(path, null, defer, token, options: options) :
            OpenObservedCoreAsync(path, previous, observationFormat, options, token);
    }

    private async Task<ContentReadSession> OpenCoreAsync(string path, TextSourceObservation? previous, bool prepareObservation,
        CancellationToken cancellationToken, bool asciiObservation = false, TextReadOptions options = default, string? extensionOverride = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try { path = LocalSourcePathPolicy.ValidateEnumerated(path); }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return new BufferedSession("", "file", ReadCoverage.Unreadable, "无法读取这个位置，请重新选择文件或文件夹", null,
            failureKind: PathValidationFailureKind(error)); }
        var extension = extensionOverride ?? Path.GetExtension(path);
        options = options with { ConverterReaders = ConverterReaderSelectionContract.Copy(options.ConverterReaders) };
        if (options.ConverterReaders is not null || options.ExpectedConverter is not null)
        {
            if (extensionOverride is not null || previous is not null || prepareObservation || asciiObservation || options.FilterReaders is not null || options.ExpectedFilter is not null)
                throw new NotSupportedException("转换器不能用于容器临时文件、按需检查或IFilter混合路线。");
            if (!ExternalConverterContract.Available) throw new NotSupportedException("转换器执行尚未开放。");
            if (options.ExpectedConverter is not null || options.ConverterReaders!.Plans.Any(plan =>
                string.Equals(plan.Extension, extension, StringComparison.OrdinalIgnoreCase)))
                return await OpenSelectedConverterAsync(path, options, cancellationToken).ConfigureAwait(false);
        }
        options = options with { DocumentReaders = DocumentReaderSelection.Copy(options.DocumentReaders) };
        options = options with { FilterReaders = FilterReaderSelectionContract.Copy(options.FilterReaders) };
        if (options.ExpectedFilter is not null || options.FilterReaders is not null)
        {
            if (extensionOverride is not null || previous is not null || prepareObservation || asciiObservation)
                throw new NotSupportedException("IFilter选择不能用于容器临时文件或按需检查。");
            // Check the feature gate even when this file has no selected extension:
            // a closed request must not partially execute through other readers.
            FilterConfigurationContract.RequireAvailable(true);
            if (options.ExpectedFilter is not null || options.FilterReaders!.Modules.Any(module =>
                string.Equals(module.Extension, extension, StringComparison.OrdinalIgnoreCase)))
                return await OpenSelectedFilterAsync(path, options, cancellationToken).ConfigureAwait(false);
        }
        var isDocument = IsDocumentExtension(extension);
        var documentReaderDisabled = isDocument && DocumentReaderSelection.IsDisabled(options.DocumentReaders, extension);
        DocumentReadObservation? documentObservation = isDocument && !documentReaderDisabled ? new() : null;
        BufferedSession Failure(string provider, string reason, ContentReadFailureKind? failureKind = null) =>
            new("", provider, ReadCoverage.Unreadable, reason, null, sourceChangedDuringRead: documentObservation?.Changed == true,
                failureKind: failureKind);
        try
        {
            if (documentObservation is not null) return await OpenDocumentAsync(path, extension, cancellationToken, documentObservation, options).ConfigureAwait(false);
            if (!documentReaderDisabled && !TextExtensions.Contains(extension) && !options.ReadUnknownAsText)
            {
                // Discovery may have observed a file that disappeared before this read.
                var attributes = File.GetAttributes(LocalSourcePathPolicy.Validate(path));
                cancellationToken.ThrowIfCancellationRequested();
                if ((attributes & FileAttributes.Directory) != 0)
                    return Failure("file", "文件已变为文件夹，未检查正文");
                return new BufferedSession("", "unsupported", ReadCoverage.Unreadable, "暂不支持读取这种文件的内容", null,
                    failureKind: ContentReadFailureKind.UnsupportedFormat);
            }
            return await TextSession.OpenAsync(this, path, sourceReads, previous, prepareObservation, cancellationToken,
                enableAsciiEarly: enableAsciiEarly, asciiObservation: asciiObservation, options: options).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) { CheckReadFailure(error); throw; }
        catch (Exception error) when (documentObservation is not null && error is (FileNotFoundException or DirectoryNotFoundException))
        { return DocumentOpenMissingFailure(path, error, cancellationToken, documentObservation!.Changed); }
        catch (UnauthorizedAccessException error) when (documentObservation is not null)
        { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("document", "文件或文档读取环境无法访问，请检查后重试。"); }
        catch (OwnedStaging.ReaderWorkspace.ReaderSessionCapacityException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("document", ReaderWorkspaceFullReason); }
        catch (OwnedStaging.ReaderWorkspace.ReaderWorkspaceUnavailableException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("document", "文档读取环境暂不可用，文件未检查。"); }
        catch (ReaderAssetInvalidException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("document", error.Message); }
        catch (ReaderCapacityException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("document", error.Message); }
        catch (ReaderUnavailableException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("document", error.Message); }
        catch (ArgumentException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("file", "无法读取这个位置，请重新选择文件或文件夹"); }
        catch (UnauthorizedAccessException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("file", "无法读取文件，请检查文件位置和访问权限。", ContentReadFailureKind.AccessBlocked); }
        catch (System.Security.SecurityException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("file", "文件或读取环境不可访问，请检查后重试。"); }
        catch (FileNotFoundException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("file", "文件已不存在", ContentReadFailureKind.SourceMissing); }
        catch (DirectoryNotFoundException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("file", "所在位置已不存在", ContentReadFailureKind.SourceMissing); }
        catch (IOException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("file", "文件正在使用或无法读取"); }
        catch (System.ComponentModel.Win32Exception error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("document", "文档读取环境无法启动，文件未检查"); }
        catch (System.Runtime.InteropServices.COMException error) { CheckReadFailure(error); cancellationToken.ThrowIfCancellationRequested(); return Failure("document", "文档读取环境不可用，文件未检查"); }
    }

    private sealed class DocumentReadObservation { public bool Changed { get; set; } }

    // The path probe can establish a denied location, but not why other local-path checks failed.
    internal static ContentReadFailureKind? PathValidationFailureKind(Exception error) =>
        error is UnauthorizedAccessException ? ContentReadFailureKind.AccessBlocked : null;

    private static BufferedSession DocumentOpenMissingFailure(string path, Exception failure, CancellationToken token, bool changedDuringRead)
    {
        CheckReadFailure(failure);
        token.ThrowIfCancellationRequested();
        try
        {
            // A missing worker input or output does not prove that the user's file is missing.
            var attributes = File.GetAttributes(LocalSourcePathPolicy.Validate(path));
            token.ThrowIfCancellationRequested();
            return (attributes & FileAttributes.Directory) != 0
                ? new BufferedSession("", "document", ReadCoverage.Unreadable, "文件已变为文件夹，未检查正文", null, sourceChangedDuringRead: changedDuringRead)
                : new BufferedSession("", "document", ReadCoverage.Unreadable, "文档读取组件暂不可用，文件未检查", null, sourceChangedDuringRead: changedDuringRead);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            CheckReadFailure(error);
            token.ThrowIfCancellationRequested();
            return new BufferedSession("", "file", ReadCoverage.Unreadable, "文件已不存在", null,
                sourceChangedDuringRead: changedDuringRead, failureKind: ContentReadFailureKind.SourceMissing);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            CheckReadFailure(error);
            token.ThrowIfCancellationRequested();
            return new BufferedSession("", "document", ReadCoverage.Unreadable, "无法确认文件状态，文档未检查", null, sourceChangedDuringRead: changedDuringRead);
        }
    }
}
