using System.Text.Json.Serialization;

namespace Search.Contracts;

public sealed record ScanComparisonQuery(string EarlierJobId, string LaterJobId, long? EarlierBoundary = null,
    long? LaterBoundary = null, string? Cursor = null, ScanComparisonChange? Change = null,
    bool ConfirmedOnly = false, int PageSize = 32);
public sealed record ScanComparisonObservation(string JobId, string ItemId, long Sequence, string Path, bool IsDirectory,
    MatchStatus Match, ReadCoverage Coverage, string? Reason, string? Provider, string? SourceHash,
    DateTimeOffset Modified, DateTimeOffset? RecheckedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ArchiveMemberReference? ArchiveMember = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MailAttachmentReference? MailAttachment = null)
{
    public bool HasDeferredRead { get; init; }
    public RecheckSourceRelation? SourceRelation { get; init; }
}
public sealed record ScanComparisonRow(ScanComparisonObservation? Earlier, ScanComparisonObservation? Later,
    ScanComparisonDecision Decision);
public sealed record ScanComparisonPage(ScanComparisonContext Context, ScanComparisonRow[] Rows, string? NextCursor,
    int ExaminedPairs);

public static class ScanComparisonQueryContract
{
    public const int MaximumPageSize = 100;
    public const int MaximumExaminedPairs = 256;
    public const int MaximumCursorCharacters = 8192;
    public static ScanComparisonQuery Copy(ScanComparisonQuery request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Id(request.EarlierJobId) || !Id(request.LaterJobId) || request.EarlierJobId == request.LaterJobId ||
            request.EarlierBoundary < 0 || request.LaterBoundary < 0 ||
            request.PageSize is < 1 or > MaximumPageSize || request.Change is { } change && !Enum.IsDefined(change) ||
            request.Cursor is not null && (request.Cursor.Length is < 1 or > MaximumCursorCharacters ||
                !PreviewLayoutContract.WellFormed(request.Cursor)))
            throw new ArgumentException("扫描对照查询无效。");
        return request with { };
    }
    public static bool Id(string? value) => value is { Length: > 0 and <= 256 } &&
        PreviewLayoutContract.WellFormed(value) && !value.Any(char.IsControl) && !string.IsNullOrWhiteSpace(value);
    public static ScanComparisonObservation Observation(ResultItem item) => new(item.JobId, item.Id, item.Sequence,
        item.Path, item.IsDirectory, item.Match, item.Coverage, item.Reason, item.Provider, item.SourceHash,
        item.Modified, item.Recheck?.ObservedAt,
        item.ArchiveMember is null ? null : ArchiveMemberContract.Copy(item.ArchiveMember),
        item.MailAttachment is null ? null : MailAttachmentContract.CopyResult(item))
    { HasDeferredRead = item.DeferredSearch is not null, SourceRelation = item.Recheck?.SourceRelation };
}

