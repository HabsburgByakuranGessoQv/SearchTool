using System.Text;
using System.Text.Json.Serialization;

namespace Search.Contracts;

// A separate optional endpoint leaves the original sequence-page contract
// unchanged. Cursors are saved record sequences, never live-store cursors.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableOrderedPageRequest(
    [property: JsonRequired] PortableViewPageRequest Page,
    [property: JsonRequired] string Sort,
    [property: JsonRequired] bool Descending,
    [property: JsonRequired] long? StartAtSequence = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableOrderedPage(
    [property: JsonRequired] string Sort,
    [property: JsonRequired] bool Descending,
    [property: JsonRequired] long? StartAtSequence,
    [property: JsonRequired] PortableViewPage Page);

public static class PortableViewOrder
{
    public static string Normalize(string sort) => sort?.ToLowerInvariant() switch
    {
        "path" => "path", "name" => "name", "type" => "type", "count" => "count",
        "size" => "size", "modified" => "modified", "created" => "created",
        "accessed" => "accessed", "sequence" => "sequence",
        _ => throw Invalid()
    };

    // Keep this module-local projection in parity with native schema 32 queries.
    // The portable file keeps the original ResultItem, not duplicated sort data.
    public static object Key(ResultItem item, string sort) => Normalize(sort) switch
    {
        "path" => item.Path,
        "name" => item.Name,
        "type" => item.IsDirectory ? "*" : item.Extension,
        "size" => item.Size,
        "modified" => item.Modified.UtcTicks,
        "created" => item.CreatedUtc?.UtcTicks ?? -1L,
        "accessed" => item.AccessedUtc?.UtcTicks ?? -1L,
        "sequence" => item.Sequence,
        "count" => CountKey(item),
        _ => throw Invalid()
    };

    private static long CountKey(ResultItem item) => item.CountComplete && item.RuleResults.All(rule => rule.CountComplete) &&
        !item.IsDirectory && item.Coverage != ReadCoverage.Excluded &&
        item.Provider != RuleSet.NameOnlyProvider && item.Provider != FileHashContract.Provider && !item.ChangedDuringRead &&
        !(item.MatchCount > 0 && item.Provider == "document:segments-v1" &&
          item.Extension is ".xlsx" or ".xlsm" or ".xltx" or ".xltm" or ".xls" or ".xlt" or ".ods" &&
          item.ScanLayoutIdentity?.StartsWith("v2:", StringComparison.Ordinal) != true)
        ? item.MatchCount : -1L;

    public static int Compare(ResultItem left, ResultItem right, string sort, bool descending)
    {
        var first = Key(left, sort); var second = Key(right, sort);
        var compared = first is string text ? Binary(text, (string)second) : ((long)first).CompareTo((long)second);
        if (compared == 0) compared = Binary(left.Id, right.Id);
        // Native snapshots have one version per identity. History needs one
        // additional stable tie-breaker without altering snapshot ordering.
        if (compared == 0) compared = left.Sequence.CompareTo(right.Sequence);
        return descending ? -Math.Sign(compared) : Math.Sign(compared);
    }

    private static int Binary(string left, string right) =>
        Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right));

    public static void Validate(PortableOrderedPageRequest request, long boundary = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(request);
        PortableViewContract.Validate(request.Page);
        if (Normalize(request.Sort) != request.Sort || boundary < 0 || request.Page.AfterSequence > boundary ||
            request.StartAtSequence is { } start && (start <= 0 || start > boundary || request.Page.AfterSequence != 0))
            throw Invalid();
    }

    public static void Validate(PortableOrderedPage result, PortableOrderedPageRequest request, long boundary)
    {
        Validate(request, boundary);
        if (result is null || result.Sort != request.Sort || result.Descending != request.Descending ||
            result.StartAtSequence != request.StartAtSequence || result.Page is not { } page) throw Invalid();
        var query = request.Page;
        if (page.ViewId != query.ViewId || page.JobId != query.JobId || page.IncludeHistory != query.IncludeHistory ||
            page.Filter != query.Filter || page.AfterSequence < 0 || page.AfterSequence > boundary ||
            request.StartAtSequence is null && page.AfterSequence != query.AfterSequence ||
            page.StoredCount < 0 || page.StoredCount > PortableWorkspaceContract.MaximumRecords ||
            page.Items is null || page.Items.Length > query.PageSize || page.Items.LongLength > page.StoredCount)
            throw Invalid();
        var sequences = new HashSet<long>();
        ResultItem? previous = null;
        foreach (var record in page.Items)
        {
            if (record is null || !Enum.IsDefined(record.Role) || !query.IncludeHistory && record.Role != PortableResultRole.Snapshot ||
                record.Item is not { } item || item.JobId != query.JobId || item.Sequence <= 0 || item.Sequence > boundary ||
                item.Sequence == page.AfterSequence || !sequences.Add(item.Sequence) ||
                !PortableWorkspaceContract.Identifier(item.Id) || string.IsNullOrWhiteSpace(item.Path) ||
                !PreviewLayoutContract.WellFormed(item.Path) ||
                query.Filter is { Length: > 0 } filter && !item.DisplayPath.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                previous is not null && Compare(previous, item, request.Sort, request.Descending) >= 0) throw Invalid();
            PortableAnnotations.ValidateEntry(record);
            previous = item;
        }
        if (request.StartAtSequence is { } expected && (page.Items.Length == 0 || page.Items[0].Item.Sequence != expected) ||
            page.NextSequence is { } next && (page.Items.Length == 0 || next != page.Items[^1].Item.Sequence))
            throw Invalid();
    }

    private static InvalidDataException Invalid() => new("保存视图的排序或分页位置无法确认。");
}
