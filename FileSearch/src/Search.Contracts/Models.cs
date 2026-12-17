using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

public static class Protocol
{
    // Older hosts must not silently apply older matching semantics to a new request.
    public const int Version = 153;
    public const int MaxFrameBytes = 1024 * 1024;
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        MaxDepth = 32
    };
}

public enum JobStatus { Queued, Running, Pausing, Paused, Stopping, Stopped, Completed, CompletedWithIssues, Failed, RecoveryNeeded }
public enum MatchStatus { Matched, NotMatched, Undetermined }
public enum ReadCoverage { Complete, Partial, Unreadable, NotScanned, Excluded, Deferred }
// Numeric values are persisted. A missing value means the reader did not confirm a cause.
public enum ContentReadFailureKind { AccessBlocked = 1, SourceMissing = 2, UnsupportedFormat = 3 }
public enum PreviewContentStatus { Unknown = 0, Available = 1, Unavailable = 2, NotApplicable = 3 }
public enum ConditionType { Words, All, Any, Not, WordList, FileHash, FuzzyText, LegacyWordPattern, Near, LineRange, VisualPattern, LegacyMatchedRows }
public enum RuleRelation { Any, All }
public enum ResultView { Legacy, Found, Undetermined, Issues, All }
public enum FileDateKind { Modified, Created, Accessed }
public enum FileNameScope { Name, FullPath }
public enum SearchTarget { Files, Folders, FilesAndFolders }
public enum SearchProcessingStrategy { MultiPhase, Immediate, Deferred }
public enum TextFileEncoding { Automatic, Utf8, Utf16LittleEndian, Utf16BigEndian, Utf32LittleEndian, Utf32BigEndian, Gb18030, Windows1252, LegacySevenBit }
public enum TextLineEndingMode { All, WindowsOnly, WindowsAndLf, WindowsAndCr }
public enum CompressedDocumentReadMode { ExtractedText, RawTextParts, Deep }
public sealed record ContentLineRange(int First, int? Last = null)
{
    public bool IsValid() => First >= 1 && (Last is null || Last >= First);
}

public sealed record RuleCondition
{
    public ConditionType Type { get; init; } = ConditionType.Words;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LegacyRowCounting? LegacyRows { get; init; }
    public string[] Words { get; init; } = [];
    public RuleCondition[] Children { get; init; } = [];
    public bool RequireAll { get; init; }
    public bool WholeWords { get; init; }
    public WordListReference? WordList { get; init; }
    public WordListSnapshot? WordListSource { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FileHashCondition? FileHash { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FuzzyTextCondition? FuzzyText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeFileName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeFolderPath { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ContentLineRange? BodyLines { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BodyLineByLine { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaximumGap { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SeparateNearTerms { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLineLength { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ContentLineRange? LineRange { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VisualPatternSpec? VisualPattern { get; init; }
}

public sealed record ScanRequest
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LinkedScanSelection? LinkedScan { get; init; }
    public string[] Roots { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResultScopeReference? ResultScope { get; init; }
    public bool IncludeSubfolders { get; init; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SearchArchives { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExpandCompoundTar { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SearchMailAttachments { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public SearchTarget Target { get; init; }
    public string[] ExcludedRoots { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FolderPathFilter? FolderFilter { get; init; }
    public string[] Extensions { get; init; } = [];
    public string? NameContains { get; init; }
    public NameCondition? NameCondition { get; init; }
    public FileNameScope NameScope { get; init; }
    public long? MinimumBytes { get; init; }
    public long? MaximumBytes { get; init; }
    public DateTimeOffset? ModifiedAfter { get; init; }
    public DateTimeOffset? ModifiedBefore { get; init; }
    public FileDateKind DateKind { get; init; }
    // Keep legacy modification bounds unchanged; these bounds belong only to creation/access modes.
    public DateTimeOffset? DateAfter { get; init; }
    public DateTimeOffset? DateBefore { get; init; }
    public int? RecentDays { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CalendarDatePeriod? DatePeriod { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CustomFileDateRange? CustomDateRange { get; init; }
    public FileAttributes RequiredAttributes { get; init; }
    public FileAttributes ExcludedAttributes { get; init; }
    public RuleCondition? Content { get; init; }
    public bool MatchCase { get; init; }
    public bool? ContentMatchCase { get; init; }
    public RuleSet[] SelectedRules { get; init; } = [];
    public RuleRelation RuleRelation { get; init; } = RuleRelation.Any;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequireContentAndAnyRule { get; init; }
    public bool IsRuleTrial { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ScanExecutionSettings? Execution { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public SearchProcessingStrategy ProcessingStrategy { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public TextFileEncoding TextEncoding { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public TextLineEndingMode TextLineEndings { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReadUnknownAsText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CompressedDocumentReadMode CompressedDocumentMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DocumentReaderSelection? DocumentReaders { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FilterReaderSelection? FilterReaders { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ConverterReaderSelection? ConverterReaders { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DeferMatchCounts { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MatchContextOptions? MatchContext { get; init; }
}

public sealed record MatchLocation(long Offset, int Length, string Word, string? Location = null)
{
    public string[] RuleIds { get; init; } = [];
}
public sealed record RuleResult(string RuleId, MatchStatus Match, long MatchCount, bool CountComplete);
public sealed record ResultItem
{
    public const string ChangedDuringReadReason = "读取时文件发生变化，请重新检查。";
    public const string ChangedDuringReadWithCleanupReason = ChangedDuringReadReason + " " + LegacyRowCounting.SnapshotCleanupWarning;
    public string Id { get; init; } = "";
    public string JobId { get; init; } = "";
    public string Path { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArchiveMemberReference? ArchiveMember { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MailAttachmentReference? MailAttachment { get; init; }
    // Historical mailbox results may retain their original display spelling so
    // that stored filename matches and counts keep their scan-time meaning.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LegacyMailName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsDirectory { get; init; }
    public string Name
    {
        get
        {
            if (MailAttachment is { } attachment)
            {
                if (LegacyMailName)
                {
                    _ = MailAttachmentContract.Copy(attachment);
                    var separator = Math.Max(attachment.Name.LastIndexOf('/'), attachment.Name.LastIndexOf('\\'));
                    return attachment.Name[(separator + 1)..];
                }
                return MailAttachmentContract.Describe(attachment).Name;
            }
            if (ArchiveMember is { } member) return ArchiveMemberContract.Describe(member).Name;
            var name = System.IO.Path.GetFileName(IsDirectory ? System.IO.Path.TrimEndingDirectorySeparator(Path) : Path);
            return IsDirectory && name.Length == 0 ? Path : name;
        }
    }
    public string Folder => System.IO.Path.GetDirectoryName(IsDirectory ? System.IO.Path.TrimEndingDirectorySeparator(Path) : Path) ?? "";
    [JsonIgnore]
    public string DisplayFolder => MailAttachment is { } attachment ? MailAttachmentContract.Describe(attachment).Folder :
        ArchiveMember is { } member ? ArchiveMemberContract.Describe(member).Folder : Folder;
    [JsonIgnore]
    public string DisplayPath => MailAttachment is { } attachment ? LegacyMailName ? MailAttachmentContract.Describe(attachment).Folder + "\\" + Name : MailAttachmentContract.Describe(attachment).FullPath :
        ArchiveMember is { } member ? ArchiveMemberContract.Describe(member).FullPath : Path;
    public string Extension => IsDirectory ? "" : System.IO.Path.GetExtension(ArchiveMember is null && MailAttachment is null ? Path : Name).ToLowerInvariant();
    public long Size { get; init; }
    public DateTimeOffset Modified { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? CreatedUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AccessedUtc { get; init; }
    public MatchStatus Match { get; init; }
    public ReadCoverage Coverage { get; init; }
    public long MatchCount { get; init; }
    public bool CountComplete { get; init; } = true;
    public string? Reason { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ContentReadFailureKind? FailureKind { get; init; }
    // Recognize only these two canonical reasons, never an arbitrary prefix. Old
    // records and their serialized fields/fingerprints remain unchanged.
    [JsonIgnore]
    public bool ChangedDuringRead => string.Equals(Reason, ChangedDuringReadReason, StringComparison.Ordinal) ||
        string.Equals(Reason, ChangedDuringReadWithCleanupReason, StringComparison.Ordinal);
    public string? Provider { get; init; }
    public long Sequence { get; init; }
    public string? SourceHash { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SelectedContentSource? SelectedContentSource { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LinkedFileSource? LinkedSource { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JointContentRejection? JointContentRejection { get; init; }
    // Fully consumed text or document extraction can carry this v1 identity.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScanLayoutIdentity { get; init; }
    public MatchLocation[] Locations { get; init; } = [];
    public RuleResult[] RuleResults { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FileHashValue[]? FileHashes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MetadataMatchEvidence? MetadataMatches { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeferredTextCheck? DeferredSearch { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResultRecheck? Recheck { get; init; }
}

// Live progress for the current execution; it is not persisted across recovery.
public sealed record ScanPassProgress(long Candidates, long Processed, bool DiscoveryCompleted);

public sealed record JobInfo
{
    public string Id { get; init; } = "";
    public string CommandId { get; init; } = "";
    public ScanRequest Request { get; init; } = new();
    public DateTimeOffset Started { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Finished { get; init; }
    public JobStatus Status { get; init; }
    // Persisted discovery work, including repeated enumeration after recovery; not a distinct-file total.
    public long Discovered { get; init; }
    public long Processed { get; init; }
    public long Matches { get; init; }
    public long Issues { get; init; }
    public long Undetermined { get; init; }
    public long LastSequence { get; init; }
    public string? Error { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ScanPassProgress? PassProgress { get; init; }
}

public sealed record PageRequest(string JobId, long? Boundary = null, string? Cursor = null,
    string? Filter = null, string? Extension = null, bool IssuesOnly = false, int PageSize = 100,
    string Sort = "path", bool Descending = false, bool IncludeAll = false,
    string[]? Extensions = null, string[]? Folders = null, string[]? RuleIds = null, ResultView View = ResultView.Legacy)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResultFilterRange? Range { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResultTextFilter[]? TextFilters { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResultAnnotationFilter? AnnotationFilter { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IssueGroup? IssueGroup { get; init; }
}
public sealed record ResultPage(ResultItem[] Items, long Boundary, string? NextCursor, long Total)
{
    public long? FoundTotal { get; init; }
    public long? UndeterminedTotal { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AnnotationBoundary { get; init; }
}
public sealed record ResultPagePreview(ResultItem[] Items, long Boundary, bool HasMore)
{
    public long? FoundTotal { get; init; }
    public long? UndeterminedTotal { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AnnotationBoundary { get; init; }
}
public sealed record PreviewRequest(string JobId, string ItemId, long Offset = 0, int Characters = 65536, long? Sequence = null,
    string? ExpectedSourceHash = null, string? ExpectedProvider = null,
    string? ExpectedLayoutHash = null, string? LayoutRuleId = null, bool FindLayout = false)
{
    public bool CurrentSource { get; init; }
    public bool BindContentIdentity { get; init; }
    public string? ExpectedContentLayoutHash { get; init; }
    public bool CurrentRules { get; init; }
}
public sealed record PreviewResponse(string Text, long Offset, bool HasMore, bool SourceChanged, string? Reason,
    MatchLocation[] Locations, string? LayoutHash = null, ReadCoverage? LayoutCoverage = null, bool LayoutChanged = false)
{
    public PreviewContentStatus? ContentStatus { get; init; }
    public bool PartialReadBoundary { get; init; }
    public string? ContentSourceHash { get; init; }
    public string? ContentProvider { get; init; }
    public string? ContentLayoutHash { get; init; }
    public bool ContentIdentityChanged { get; init; }
    public bool ContentLayoutChanged { get; init; }
}
public sealed record PreviewFindRequest(string JobId, string ItemId, long Sequence, string Text,
    long StartOffset = 0, bool Backward = false, bool MatchCase = false,
    string? ExpectedSourceHash = null, string? ExpectedProvider = null,
    bool RequireLayout = false, string? ExpectedLayoutHash = null)
{
    public bool CurrentSource { get; init; }
}
public sealed record PreviewFindHit(long Offset, int Length, string? Location);
public sealed record PreviewFindResponse(PreviewFindHit? Hit, bool Wrapped, bool SourceChanged, ReadCoverage Coverage,
    string? Reason, string? SourceHash, string? Provider, string? LayoutHash = null, bool LayoutChanged = false);
public sealed record VisualPreviewRequest(string JobId, string ItemId, long Sequence, int Page = 1,
    string? ExpectedSourceHash = null, string? ExpectedProvider = null)
{
    public bool CurrentSource { get; init; }
}
public sealed record VisualPreviewResponse(byte[] Png, int Page, int PageCount, int Width, int Height,
    bool SourceChanged, string? Reason, string? SourceHash, string? Provider);
public sealed record ExplainRequest(string JobId, string ItemId, long Sequence);
public sealed record ConditionExplanation(MatchStatus Match, MatchStatus[] Words, ConditionExplanation[] Children)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MatchSource[]? WordSources { get; init; }
}
public sealed record RuleExplanation(string RuleId, ConditionExplanation Condition)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MatchStatus? NameMatch { get; init; }
}
public sealed record ExplainResponse(bool SourceChanged, string? Reason, RuleExplanation[] Rules)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JointContentRejection? StoredJointRejection { get; init; }
}
public sealed record RpcRequest(string Command, string RequestId, JsonElement Payload, [property: JsonRequired] int ProtocolVersion = Protocol.Version);
public sealed record RpcResponse(string RequestId, bool Ok, JsonElement Payload, string? ErrorCode = null, string? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool WaitingForReadBudget = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReadingProgress = false);

public sealed record RuleSet
{
    public const string NameOnlyProvider = "名称条件";
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "新规则集";
    public RuleCondition Condition { get; init; } = new();
    public bool MatchCase { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NameCondition? NameCondition { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public FileNameScope NameScope { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NameMatchCase { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NameOnly { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RuleTextSource? NameTextSource { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RuleTextSource? BodyTextSource { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BodyFileListSnapshot { get; init; }

    public RuleSet ForExecution() => NameTextSource is null && BodyTextSource is null ? this :
        this with { NameTextSource = null, BodyTextSource = null };
}

public sealed record StartCommand(ScanRequest Request, string CommandId);
public sealed record RuleSnapshot(RuleSet[] Rules, string Token);
public sealed record RuleSaveCommand(string ExpectedToken, RuleSet[] Rules)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsLegacyRowCounting { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsLegacyPerLine { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsTextSources { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsFileListSources { get; init; }
}
public sealed record RuleSaveResponse([property: JsonRequired] bool Saved, [property: JsonRequired] RuleSet[] Rules,
    [property: JsonRequired] string Token);
public sealed record JobCommand(string JobId);
public sealed record VerifiedJobCommand([property: JsonRequired] string JobId, [property: JsonRequired] DateTimeOffset Started);
public sealed record JobSummary(string Id, DateTimeOffset Started, JobStatus Status, string Location,
    long Processed, long Matches, long Issues, long Undetermined = 0)
{
    // Display-only projection. Never use as a scan request or task identity.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? DisplaySummary { get; init; }
}
public sealed record HistoryRequest(string? Cursor = null, int PageSize = 50)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeDisplaySummary { get; init; }
}
public sealed record HistoryPage(JobSummary[] Items, string Cursor, string? NextCursor);
