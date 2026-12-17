using Search.Contracts;
using Search.Engine;

namespace Search.Application;

public sealed class InvalidExclusionPathException() : Exception("无法确认不查范围，请检查不查位置后重试。");

public interface IResultStore : IDisposable
{
    JobInfo CreateJob(JobInfo job);
    void UpdateJob(JobInfo job);
    JobInfo? GetJob(string jobId);
    JobInfo? GetJob(string jobId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = GetJob(jobId);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
    JobInfo? GetJobByCommandId(string commandId);
    JobInfo? GetJobByCommandId(string commandId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = GetJobByCommandId(commandId);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
    JobInfo[] RecentJobs();
    HistoryPage QueryHistory(HistoryRequest request, CancellationToken cancellationToken = default);
    void MarkInterruptedJobsForRecovery()
    {
        string? cursor = null;
        do
        {
            var page = QueryHistory(new(cursor, 100));
            foreach (var summary in page.Items)
            {
                if (summary.Status is not (JobStatus.Queued or JobStatus.Running or JobStatus.Pausing or JobStatus.Paused or JobStatus.Stopping)) continue;
                var job = GetJob(summary.Id) ?? throw new IOException("历史任务暂时无法读取。");
                if (job.Status is JobStatus.Queued or JobStatus.Running or JobStatus.Pausing or JobStatus.Paused or JobStatus.Stopping)
                    UpdateJob(job with { Status = JobStatus.RecoveryNeeded, Finished = null, Error = "上次任务未结束，可继续检查。" });
            }
            cursor = page.NextCursor;
        } while (cursor is not null);
    }
    long Commit(string jobId, IReadOnlyList<ResultItem> items);
    void PrepareRecovery(string jobId, CancellationToken cancellationToken = default);
    ResultPage Query(PageRequest request, CancellationToken cancellationToken = default);
    ResultItem? GetItem(string jobId, string itemId, long? sequence = null);
    ResultItem? GetItem(string jobId, string itemId, long? sequence, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = GetItem(jobId, itemId, sequence);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
    RuleSet[] GetRules();
    void SaveRules(IReadOnlyList<RuleSet> rules);
}

public interface IResultBatchCommitStore
{
    BatchCommitReceipt CommitWithFacts(string jobId, IReadOnlyList<ResultItem> items);
}

public interface IFirstPagePreviewStore
{
    ResultPagePreview QueryFirstPagePreview(PageRequest request, CancellationToken cancellationToken = default);
}

public interface IIssueGroupsStore
{
    IssueGroupsResult ReadIssueGroups(IssueGroupsRequest request, CancellationToken cancellationToken = default);
}

public sealed record BatchCommitReceipt(long Sequence, JobInfo Job);

public interface IResultRecheckStore
{
    ResultItem? GetRecheck(string jobId, string itemId, long baseSequence);
    ResultItem? GetRecheck(string jobId, string itemId, long baseSequence, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = GetRecheck(jobId, itemId, baseSequence);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
    CompleteResultResponse CommitRecheck(string jobId, string itemId, long expectedSequence,
        ResultItem item, CancellationToken cancellationToken = default);

    ResultItem? GetRecheckInput(string jobId, string itemId, long sequence, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = ((IResultStore)this).GetItem(jobId, itemId, sequence);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    JobInfo? GetRecheckJob(string jobId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = ((IResultStore)this).GetJob(jobId);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    RecheckCommitReceipt CommitRecheckWithFacts(string jobId, string itemId, long expectedSequence,
        ResultItem item, CancellationToken cancellationToken = default)
    {
        var result = CommitRecheck(jobId, itemId, expectedSequence, item, cancellationToken);
        var job = ((IResultStore)this).GetJob(jobId) ?? throw new IOException("扫描记录暂时无法读取。");
        return new(result, job);
    }
}

public sealed record RecheckCommitReceipt(CompleteResultResponse Result, JobInfo Job);

// Cancellation is a durable start decision; stores that do not implement it must not pretend to cancel.
public interface IStartCommandStore
{
    StartReceipt GetStartReceipt(string commandId);
    StartReceipt GetStartReceipt(string commandId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = GetStartReceipt(commandId);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
    StartReceipt CancelStart(string commandId);
}

public interface IResultScopeStore
{
    ResultScopeProgress BeginResultScope(BeginResultScopeCommand command, CancellationToken cancellationToken = default);
    ResultScopeProgress AppendResultScope(AppendResultScopeCommand command, CancellationToken cancellationToken = default);
    ResultScopeReference SealResultScope(SealResultScopeCommand command, CancellationToken cancellationToken = default);
    ResultScopeReference GetResultScope(string id, CancellationToken cancellationToken = default);
    ResultScopeMemberPage ReadResultScopePage(string id, long afterOrdinal, int pageSize = ResultScopeContract.BatchSize,
        CancellationToken cancellationToken = default);
}

public sealed record ResultScopeMember(string ItemId, long Sequence, string Path, bool IsDirectory,
    ArchiveMemberReference? ArchiveMember = null)
{
    public MailAttachmentReference? MailAttachment { get; init; }
}
public sealed record ResultScopeMemberPage(ResultScopeMember[] Items, long? NextCursor);

public interface IResultMemberDiscovery
{
    IAsyncEnumerable<DiscoveredResource> EnumerateMembersAsync(ScanRequest request, IReadOnlyList<ResultScopeMember> members,
        CancellationToken cancellationToken);
}

public interface IFileRecheckDiscovery
{
    Task<DiscoveredResource> RecheckAsync(ScanRequest request, ResultScopeMember member, CancellationToken cancellationToken);
}

public sealed class StartCommandCanceledException(string commandId)
    : OperationCanceledException("本次扫描准备已取消。")
{
    public string CommandId { get; } = commandId;
}

public sealed record DiscoveredResource(string Path, long Size, DateTimeOffset Modified,
    string? Error = null, bool Excluded = false, bool IsDirectory = false, bool ArchiveCandidate = false,
    ArchiveMemberReference? ArchiveMember = null, ScopedArchiveMember[]? ArchiveBatch = null, bool MailCandidate = false)
{
    public DateTimeOffset? CreatedUtc { get; init; }
    public DateTimeOffset? AccessedUtc { get; init; }
    public ContentReadFailureKind? FailureKind { get; init; }
    public MailAttachmentReference? MailAttachment { get; init; }
    public MailAttachmentReference[]? MailBatch { get; init; }
}

public interface IArchiveFileDiscovery
{
    IAsyncEnumerable<DiscoveredResource> EnumerateWithArchivesAsync(ScanRequest request, CancellationToken cancellationToken);
}

public interface IMailFileDiscovery
{
    IAsyncEnumerable<DiscoveredResource> EnumerateWithMailAsync(ScanRequest request, CancellationToken cancellationToken);
}

public interface IFileDiscovery
{
    IAsyncEnumerable<DiscoveredResource> EnumerateAsync(ScanRequest request, CancellationToken cancellationToken);
}

public interface IScanExecution
{
    bool SupportsSourceReadLimits => false;
    void Validate(ScanExecutionSettings settings)
    {
        var value = ScanExecutionContract.Copy(settings) ?? throw new ArgumentNullException(nameof(settings));
        if (value.CpuLimitPercent is not null) throw new ScanCapabilityException("处理器用量限制暂不可用，请取消限制后重试。");
        if (value.ReadLimitMegabytesPerSecond is not null && !SupportsSourceReadLimits)
            throw new ScanCapabilityException("读取速度限制暂不可用，请取消限制后重试。");
    }
    IDisposable? EnterPreparation(ScanExecutionSettings settings) { Validate(settings); return null; }
    IDisposable Enter(ScanExecutionSettings settings);
}

public sealed record LoadedWordList(WordListEntry[] Entries, WordListSnapshot Source)
{
    public byte[]? OriginalBytes { get; init; }
    // Optional identity from the opened local file handle; it is not stored in the rule.
    public WordListFileIdentity? FileIdentity { get; init; }
}

public sealed record WordListFileIdentity(uint Volume, uint IndexHigh, uint IndexLow);

public interface IWordListReader
{
    Task<LoadedWordList> ReadAsync(WordListReference reference, WordListKind kind, CancellationToken cancellationToken);
    Task<LoadedWordList> ReadOriginalAsync(WordListReference reference, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("当前词表读取组件不能保留原始内容。");
}

public sealed record FileHashRead(FileHashValue[] Values, long Bytes, DateTimeOffset Modified)
{
    public WordListFileIdentity? FileIdentity { get; init; }
}

public interface IFileHasher
{
    Task<FileHashRead> ReadAsync(string path, FileHashAlgorithm[] algorithms, CancellationToken cancellationToken);
}

// Current-rule reads require an explicit path guard from the chosen reader implementation.
public interface ILocalContentPathGuard
{
    string ValidateLocalPath(string path);
}

// Optional capability used only after a complete, unmarked text scan has detected a decoding error.
// The original session must remain alive until the returned session has been consumed and disposed.
public interface ITextEncodingRetry
{
    bool CanVerifyAsciiEarly(long charactersRead, long stableOffset) => false;
    Task<TextSourceObservation?> VerifyAsciiEarlyAsync(CancellationToken cancellationToken) => Task.FromResult<TextSourceObservation?>(null);
    bool IsUnmarkedText { get; }
    string? CompletedEncoding { get; }
    bool HasUndecodableUnmarkedText { get; }
    bool HasCompletedDecoderFailure { get; }
    bool SourceStayedStable { get; }
    bool IsStrictGbRetry => false;
    bool IsAsciiPrefixOnly => false;
    Task<ContentReadSession?> OpenStrictGbRetryAsync(CancellationToken cancellationToken);
    Task<ContentReadSession?> OpenAsciiPrefixRetryAsync(CancellationToken cancellationToken);
}

public readonly record struct TextReadOptions(TextFileEncoding Encoding, TextLineEndingMode LineEndings = default, bool ReadUnknownAsText = false,
    CompressedDocumentReadMode CompressedDocumentMode = default, DocumentReaderSelection? DocumentReaders = null)
{
    // Intent and recorded identity are constraints, never execution approval.
    public FilterReaderSelection? FilterReaders { get; init; }
    public FilterContentIdentity? ExpectedFilter { get; init; }
    public ConverterReaderSelection? ConverterReaders { get; init; }
    public ConverterContentIdentity? ExpectedConverter { get; init; }
    // Internal hint only: old parse-cache records lack per-unit provenance.
    // It never grants access or changes the selected content source.
    internal bool RequireFreshSpreadsheetUnits { get; init; }
    internal bool IsDefaultIgnoringUnitHint => (this with { RequireFreshSpreadsheetUnits = false }) == default;
    public TextLineBreaks LineBreaks => new(LineEndings is TextLineEndingMode.WindowsOnly or TextLineEndingMode.WindowsAndLf,
        LineEndings is TextLineEndingMode.WindowsOnly or TextLineEndingMode.WindowsAndCr);

    public static TextReadOptions From(ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.LinkedScan is not null)
            throw new NotSupportedException("链接任务必须使用当前授权的独立读取路线，不能丢弃来源意图后按普通路径读取。");
        return new(request.TextEncoding, request.TextLineEndings, request.ReadUnknownAsText,
            DeepDocumentSearch.FirstReadMode(request.CompressedDocumentMode), DocumentReaderSelection.Copy(request.DocumentReaders))
            { FilterReaders = FilterReaderSelectionContract.Copy(request.FilterReaders), ConverterReaders = ConverterReaderSelectionContract.Copy(request.ConverterReaders),
                RequireFreshSpreadsheetUnits = OnlyPerLineLegacyRoots(request) &&
                    request.TextLineEndings is not (TextLineEndingMode.WindowsOnly or TextLineEndingMode.WindowsAndCr) };
    }

    private static bool OnlyPerLineLegacyRoots(ScanRequest request) =>
        !request.RequireContentAndAnyRule && request.SelectedRules is { } rules &&
        (request.Content is not null || rules.Length > 0) &&
        (request.Content is null || request.Content is { Type: ConditionType.LegacyMatchedRows, BodyLineByLine: true }) &&
        rules.All(rule => rule is { NameOnly: false, NameCondition: null,
            Condition: { Type: ConditionType.LegacyMatchedRows, BodyLineByLine: true } });
}

public interface IContentReader
{
    bool SupportsAsciiOnlyObservation => false;
    // Explicitly promises that the raw route is implemented, not ignored.
    bool SupportsRawDocumentParts => false;
    Task<ContentReadSession> OpenAsync(string path, CancellationToken cancellationToken);
    Task<ContentReadSession> OpenDeferredAsync(string path, CancellationToken cancellationToken) =>
        OpenAsync(path, cancellationToken);
    Task<ContentReadSession> OpenObservedAsync(string path, TextSourceObservation previous, CancellationToken cancellationToken) =>
        OpenAsync(path, cancellationToken);
    Task<ContentReadSession> OpenObservedAsync(string path, TextSourceObservation previous, int observationFormat, CancellationToken cancellationToken) =>
        observationFormat == DeferredTextContract.Format
            ? OpenObservedAsync(path, previous, cancellationToken)
            : throw new NotSupportedException("这个读取组件暂不支持此检查记录，请重新扫描。");
    Task<ContentReadSession> OpenAsync(string path, TextReadOptions options, CancellationToken token,
        bool defer = false, TextSourceObservation? previous = null, int observationFormat = DeferredTextContract.Format)
    {
        if (!options.IsDefaultIgnoringUnitHint) throw new NotSupportedException("这个读取组件暂不能指定文字读取方式。");
        if (previous is not null) return OpenObservedAsync(path, previous, observationFormat, token);
        return defer ? OpenDeferredAsync(path, token) : OpenAsync(path, token);
    }
    Task<PreviewResponse> PreviewAsync(ResultItem item, PreviewRequest request, CancellationToken cancellationToken);
    Task<PreviewResponse> PreviewAsync(ResultItem item, PreviewRequest request, TextReadOptions options, CancellationToken token) =>
        options.IsDefaultIgnoringUnitHint ? PreviewAsync(item, request, token) :
            throw new NotSupportedException("这个读取组件暂不能指定文字读取方式。");
    Task<PreviewFindResponse> FindAsync(ResultItem item, PreviewFindRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("这个文件暂不能在预览中查找。");
    Task<PreviewFindResponse> FindAsync(ResultItem item, PreviewFindRequest request, TextReadOptions options, CancellationToken token) =>
        options.IsDefaultIgnoringUnitHint ? FindAsync(item, request, token) :
            throw new NotSupportedException("这个读取组件暂不能指定文字读取方式。");
    Task<PreviewFindResponse> FindWithLayoutAsync(ResultItem item, PreviewFindRequest request,
        LayoutDigestIdentity identity, CancellationToken cancellationToken) =>
        throw new NotSupportedException("这个文件暂不能核对预览位置。");
    bool SupportsSnapshotFind => false;
    Task<PreviewFindResponse> FindInSnapshotAsync(ContentReadSession session, PreviewFindRequest request,
        LayoutDigestIdentity identity, CancellationToken cancellationToken) =>
        throw new NotSupportedException("这个文件暂不能在预览中查找。");
    Task<VisualPreviewResponse> VisualPreviewAsync(ResultItem item, VisualPreviewRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("这个文件暂不能显示页面预览。");
}

/// <summary>A literal may span reader buffers, but must remain inside one nonempty source range.
/// Offsets and lengths are original UTF-16 units in the flattened preview text.</summary>
public sealed record ContentRange(long Offset, int Length);

/// <summary>Two alternate representations of one saved value, indexed into MatchRanges.</summary>
public sealed record ContentAlternativeGroup(int RawRangeIndex, int DisplayRangeIndex)
{
    internal static ContentAlternativeGroup[] Freeze(IReadOnlyList<ContentAlternativeGroup> groups,
        IReadOnlyList<ContentRange> ranges, CancellationToken token)
    {
        if (groups.Count > ranges.Count / 2) throw new InvalidDataException("文档内容关联过多。");
        var result = new ContentAlternativeGroup[groups.Count];
        var previous = -1;
        for (var i = 0; i < result.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var group = groups[i] ?? throw new InvalidDataException("文档内容关联无效。");
            var raw = group.RawRangeIndex; var display = group.DisplayRangeIndex;
            if (raw <= previous || raw < 0 || raw >= ranges.Count - 1 || display != raw + 1 ||
                ranges[raw].Length <= 0 || ranges[display].Length <= 0)
                throw new InvalidDataException("文档内容关联无效。");
            result[i] = group; previous = display;
        }
        return result;
    }
}

public abstract class ContentReadSession : IAsyncDisposable
{
    public virtual TextLineBreaks LineBreaks => default;
    public abstract TextReader Reader { get; }
    public abstract string Provider { get; }
    public abstract ReadCoverage Coverage { get; }
    public abstract string? Reason { get; }
    public virtual ContentReadFailureKind? FailureKind => null;
    public abstract string? SourceHash { get; }
    public virtual PreviewContentStatus? ContentStatus => null;
    public virtual PreviewContentStatus? ContentStatusAt(long offset) => ContentStatus;
    public virtual bool Protected => false;
    public virtual bool SupportsDeferredText => false;
    public virtual TextSourceObservation? CaptureTextSourceObservation() => null;
    public virtual bool? ObservedSourceChanged => null;
    // This read observed a source change; it is distinct from comparison with an older observation.
    public virtual bool SourceChangedDuringRead => false;
    // Completeness of the captured extracted text is separate from coverage of the original file.
    // It does not guarantee that the source has remained unchanged after this session was created.
    public virtual bool HasCompleteExtractedSnapshot => false;
    // Empty means a continuous text stream. Document ranges exclude display-only separators.
    public virtual IReadOnlyList<ContentRange> MatchRanges => [];
    public virtual IReadOnlyList<ContentAlternativeGroup> AlternativeGroups => [];
    // An empty group list is meaningful only when the reader explicitly confirms it.
    public virtual bool AlternativeGroupsConfirmed => false;
    public virtual string? DescribeOffset(long offset) => $"字符 {offset + 1}";
    public abstract ValueTask DisposeAsync();
}
