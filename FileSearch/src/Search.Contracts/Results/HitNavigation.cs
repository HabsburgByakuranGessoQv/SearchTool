using System.Text.Json.Serialization;

namespace Search.Contracts;

public sealed record HitNavigationCursor(long Offset, int Length);
public sealed record HitContentRange(long Offset, int Length);

// Null RuleId selects all applicable body roots; empty string denotes the temporary query root.
public sealed record HitNavigationRequest(string JobId, string ItemId, long Sequence,
    string? ExpectedSourceHash, string? ExpectedProvider, string? RuleId,
    HitNavigationCursor? Cursor, bool Backward, int PageSize = 16, string? ExpectedLayoutHash = null)
{
    public bool CurrentRules { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HitNavigationCursor? Anchor { get; init; }
}

public sealed record HitNavigationAlternative(long Offset, int Length, string Word, string? Location, string[] RuleIds,
    long ContextOffset, string ContextText)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HitContentRange? ContentRange { get; init; }
}

public sealed record HitNavigationLocation(long Offset, int Length, string Word, string? Location, string[] RuleIds,
    long ContextOffset, string ContextText)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HitNavigationAlternative? Alternative { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HitContentRange? ContentRange { get; init; }
}

// Every context is produced by the same extraction as its position. For Partial,
// EligibleCount and page flags cover only the text extracted in this request.
// Coverage is nullable so a missing wire field cannot silently become Complete (enum zero).
public enum ScanLayoutComparison { Unknown = 1, Same = 2, Different = 3, NotApplicable = 4 }

public sealed record HitNavigationResponse(HitNavigationLocation[] Locations, long EligibleCount,
    bool HasPrevious, bool HasNext, string SourceHash, string Provider, ReadCoverage? Coverage, string LayoutHash)
{
    // Null or absent is invalid on the wire. Unknown is an explicit, valid state.
    [JsonRequired]
    public ScanLayoutComparison? ScanLayoutComparison { get; init; }
    public MatchStatus? CurrentMatch { get; init; }
    public RuleResult[]? CurrentRuleResults { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AlternativeGrouping { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AlternativeFallback { get; init; }
    // One-based within the selected rule scope and this extraction. Older hosts omit it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? FirstOrdinal { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HitNavigationCursor? ResolvedAnchor { get; init; }
}

public static class HitNavigationContract
{
    public static void Validate(HitNavigationRequest value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (string.IsNullOrWhiteSpace(value.JobId) || value.JobId.Length > 256 ||
            string.IsNullOrWhiteSpace(value.ItemId) || value.ItemId.Length > 256 || value.Sequence <= 0 ||
            (value.ExpectedSourceHash is null) != (value.ExpectedProvider is null) ||
            value.ExpectedSourceHash is null && (!value.CurrentRules || value.Cursor is not null || value.ExpectedLayoutHash is not null) ||
            value.ExpectedSourceHash is { } source && (source.Length != 64 || source.Any(ch => !Uri.IsHexDigit(ch)) ||
                string.IsNullOrWhiteSpace(value.ExpectedProvider) || value.ExpectedProvider.Length > 128 ||
                value.CurrentRules && value.ExpectedProvider is not ("text" or "document:segments-v1")) ||
            value.RuleId is { Length: > 128 } || value.RuleId is { Length: > 0 } id && string.IsNullOrWhiteSpace(id) ||
            value.PageSize is < 1 or > 32 ||
            value.Cursor is not null && value.ExpectedLayoutHash is null ||
            value.Anchor is not null && (value.Cursor is not null || value.Backward || value.ExpectedLayoutHash is null ||
                value.ExpectedProvider != "document:segments-v1") ||
            value.ExpectedLayoutHash is { } layout && (layout.Length != 64 || layout.Any(ch => !Uri.IsHexDigit(ch))) ||
            value.Cursor is { } cursor && (cursor.Offset < 0 || cursor.Length <= 0 || cursor.Offset > long.MaxValue - cursor.Length) ||
            value.Anchor is { } anchor && (anchor.Offset < 0 || anchor.Length is < 1 or > 32768 || anchor.Offset > long.MaxValue - anchor.Length))
            throw new ArgumentException("位置查找信息无效，请重新选择文件。", nameof(value));
    }

    public static void Validate(HitNavigationResponse value, HitNavigationRequest request)
    {
        ArgumentNullException.ThrowIfNull(value);
        Validate(request);
        if (value.Locations is null || value.Locations.Length > request.PageSize || value.EligibleCount < value.Locations.Length ||
            value.SourceHash is not { Length: 64 } || value.SourceHash.Any(ch => !Uri.IsHexDigit(ch)) ||
            request.ExpectedSourceHash is not null && !string.Equals(value.SourceHash, request.ExpectedSourceHash, StringComparison.OrdinalIgnoreCase) ||
            request.ExpectedProvider is not null && !string.Equals(value.Provider, request.ExpectedProvider, StringComparison.Ordinal) ||
            value.LayoutHash is not { Length: 64 } || value.LayoutHash.Any(ch => !Uri.IsHexDigit(ch)) ||
            request.ExpectedLayoutHash is { } expected && !string.Equals(expected, value.LayoutHash, StringComparison.OrdinalIgnoreCase) ||
            value.ScanLayoutComparison is not { } comparison || !Enum.IsDefined(comparison) ||
            value.Coverage is not (ReadCoverage.Complete or ReadCoverage.Partial) ||
            value.Provider is not ("text" or "document:segments-v1") ||
            value.ResolvedAnchor is { } anchor && (request.Anchor is null || !value.AlternativeGrouping ||
                anchor.Offset < 0 || anchor.Length is < 1 or > 32768 || anchor.Offset > long.MaxValue - anchor.Length) ||
            value.AlternativeGrouping && value.Provider != "document:segments-v1" ||
            value.AlternativeFallback && (value.Provider != "document:segments-v1" || value.AlternativeGrouping || !request.CurrentRules) ||
            request.CurrentRules && comparison != ScanLayoutComparison.Unknown ||
            !request.CurrentRules && value.Provider == "document:segments-v1" &&
                comparison == ScanLayoutComparison.NotApplicable ||
            !request.CurrentRules && value.Provider == "text" && comparison == ScanLayoutComparison.NotApplicable)
            throw new ArgumentException("返回的文件位置无法确认。", nameof(value));

        HitNavigationLocation? previous = null;
        if (request.CurrentRules)
        {
            if (value.CurrentMatch is not { } status || !Enum.IsDefined(status) ||
                value.CurrentRuleResults is not { Length: > 0 and <= 64 } results ||
                results.Any(result => result is null || result.RuleId is null || result.RuleId.Length > 128 ||
                    result.RuleId.Length != 0 && string.IsNullOrWhiteSpace(result.RuleId) ||
                    !PreviewLayoutContract.WellFormed(result.RuleId) || !Enum.IsDefined(result.Match) || result.MatchCount < 0) ||
                results.Select(result => result.RuleId).Distinct(StringComparer.Ordinal).Count() != results.Length ||
                request.RuleId is { } selected && !results.Any(result => result.RuleId == selected))
                throw new ArgumentException("当前规则结果无法确认。", nameof(value));
        }
        else if (value.CurrentMatch is not null || value.CurrentRuleResults is not null)
            throw new ArgumentException("返回的文件位置无法确认。", nameof(value));
        var words = 0;
        foreach (var hit in value.Locations)
        {
            if (hit is null || hit.Offset < 0 || hit.Length is < 1 or > 32768 || hit.Offset > long.MaxValue - hit.Length ||
                hit.Word is null || hit.Word.Length != hit.Length || !PreviewLayoutContract.WellFormed(hit.Word) ||
                hit.Location?.Length > 1024 || hit.Location is not null && !PreviewLayoutContract.WellFormed(hit.Location) ||
                hit.ContextOffset < 0 || hit.ContextText is null || hit.ContextText.Length > hit.Length + 802 ||
                !PreviewLayoutContract.WellFormed(hit.ContextText) ||
                hit.ContextOffset > long.MaxValue - hit.ContextText.Length ||
                hit.RuleIds is null || hit.RuleIds.Length is < 1 or > 64 ||
                hit.RuleIds.Any(id => id is null || id.Length > 128 || id.Length != 0 && string.IsNullOrWhiteSpace(id) || !PreviewLayoutContract.WellFormed(id)) ||
                hit.RuleIds.Distinct(StringComparer.Ordinal).Count() != hit.RuleIds.Length ||
                request.RuleId is { } selected && !hit.RuleIds.Contains(selected, StringComparer.Ordinal) ||
                request.Cursor is { } boundary && (request.Backward ? Compare(hit.Offset, hit.Length, boundary.Offset, boundary.Length) >= 0 :
                    Compare(hit.Offset, hit.Length, boundary.Offset, boundary.Length) <= 0) ||
                previous is not null && Compare(previous.Offset, previous.Length, hit.Offset, hit.Length) >= 0 ||
                hit.ContentRange is { } range && (value.Provider != "document:segments-v1" || !ValidRange(range, hit.Offset, hit.Length) ||
                    !ValidRange(range, hit.ContextOffset, hit.ContextText.Length)))
                throw new ArgumentException("返回的文件位置无法确认。", nameof(value));
            words += hit.Length;
            if (words > 32768) throw new ArgumentException("返回的文件位置过多，请重试。", nameof(value));
            var local = hit.Offset - hit.ContextOffset;
            if (local < 0 || local > hit.ContextText.Length - hit.Length || local > 401 ||
                hit.ContextText.Length - local - hit.Length > 401 ||
                !hit.ContextText.AsSpan((int)local, hit.Length).SequenceEqual(hit.Word.AsSpan()))
                throw new ArgumentException("返回的文件位置与预览不一致。", nameof(value));
            if (hit.Alternative is { } alternate)
            {
                if (value.Provider != "document:segments-v1" || alternate.Offset < 0 || alternate.Length is < 1 or > 32768 ||
                    alternate.Offset > long.MaxValue - alternate.Length ||
                    alternate.Offset < hit.Offset + hit.Length && hit.Offset < alternate.Offset + alternate.Length ||
                    alternate.Word is null || alternate.Word.Length != alternate.Length || !PreviewLayoutContract.WellFormed(alternate.Word) ||
                    alternate.Location?.Length > 1024 || alternate.Location is not null && !PreviewLayoutContract.WellFormed(alternate.Location) ||
                    alternate.ContextOffset < 0 || alternate.ContextText is null || alternate.ContextText.Length > alternate.Length + 802 ||
                    !PreviewLayoutContract.WellFormed(alternate.ContextText) || alternate.ContextOffset > long.MaxValue - alternate.ContextText.Length ||
                    alternate.RuleIds is null || alternate.RuleIds.Length is < 1 or > 64 ||
                    alternate.RuleIds.Any(id => id is null || id.Length > 128 || id.Length != 0 && string.IsNullOrWhiteSpace(id) || !PreviewLayoutContract.WellFormed(id)) ||
                    alternate.RuleIds.Distinct(StringComparer.Ordinal).Count() != alternate.RuleIds.Length ||
                    alternate.ContentRange is { } altRange && (!ValidRange(altRange, alternate.Offset, alternate.Length) ||
                        !ValidRange(altRange, alternate.ContextOffset, alternate.ContextText.Length)))
                    throw new ArgumentException("返回的文件位置无法确认。", nameof(value));
                words += alternate.Length;
                if (words > 32768) throw new ArgumentException("返回的文件位置过多，请重试。", nameof(value));
                var alternateLocal = alternate.Offset - alternate.ContextOffset;
                if (alternateLocal < 0 || alternateLocal > alternate.ContextText.Length - alternate.Length || alternateLocal > 401 ||
                    alternate.ContextText.Length - alternateLocal - alternate.Length > 401 ||
                    !alternate.ContextText.AsSpan((int)alternateLocal, alternate.Length).SequenceEqual(alternate.Word.AsSpan()))
                    throw new ArgumentException("返回的文件位置与预览不一致。", nameof(value));
            }
            previous = hit;
        }

        if (value.Locations.Length == 0)
        {
            if (value.HasPrevious || value.HasNext || request.Cursor is null && value.EligibleCount != 0)
                throw new ArgumentException("返回的文件位置无法确认。", nameof(value));
        }
        else
        {
            var outside = (value.HasPrevious ? 1L : 0L) + (value.HasNext ? 1L : 0L);
            if (value.EligibleCount < value.Locations.Length + outside ||
                value.EligibleCount > value.Locations.Length && outside == 0 ||
                request.Cursor is null && (request.Backward ? value.HasNext : value.HasPrevious))
                throw new ArgumentException("返回的文件位置无法确认。", nameof(value));
        }
        if (value.FirstOrdinal is { } ordinal)
        {
            var remaining = value.EligibleCount - value.Locations.Length;
            if (value.Locations.Length == 0 || value.AlternativeFallback || ordinal < 1 || ordinal - 1 > remaining ||
                value.HasPrevious != (ordinal > 1) || value.HasNext != (ordinal - 1 < remaining))
                throw new ArgumentException("返回的命中顺序无法确认。", nameof(value));
        }
    }

    private static bool ValidRange(HitContentRange range, long offset, int length) => range.Offset >= 0 && range.Length > 0 &&
        range.Offset <= long.MaxValue - range.Length && offset >= range.Offset && offset <= range.Offset + range.Length - length;

    private static int Compare(long leftOffset, int leftLength, long rightOffset, int rightLength)
    {
        var order = leftOffset.CompareTo(rightOffset);
        return order != 0 ? order : leftLength.CompareTo(rightLength);
    }
}
