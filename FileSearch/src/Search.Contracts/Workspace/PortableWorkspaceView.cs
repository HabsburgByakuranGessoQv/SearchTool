using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableViewOpen(
    [property: JsonRequired] string ViewId,
    [property: JsonRequired] PortableWorkspaceCommand Selection)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeSearchCaptions { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableViewClosed([property: JsonRequired] string ViewId, [property: JsonRequired] bool Closed);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableWorkspaceView(
    [property: JsonRequired] string ViewId,
    [property: JsonRequired] PortableWorkspaceImportReceipt Saved,
    [property: JsonRequired] int IdleSeconds)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? SearchCaptions { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableViewSession(
    [property: JsonRequired] string ViewId,
    [property: JsonRequired] string JobId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableViewClose([property: JsonRequired] string ViewId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableViewPageRequest(
    [property: JsonRequired] string ViewId,
    [property: JsonRequired] string JobId,
    [property: JsonRequired] long AfterSequence = 0,
    [property: JsonRequired] int PageSize = 64,
    [property: JsonRequired] bool IncludeHistory = false,
    [property: JsonRequired] string? Filter = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableViewPage(
    [property: JsonRequired] string ViewId,
    [property: JsonRequired] string JobId,
    [property: JsonRequired] long AfterSequence,
    [property: JsonRequired] bool IncludeHistory,
    [property: JsonRequired] string? Filter,
    [property: JsonRequired] long StoredCount,
    [property: JsonRequired] PortableWorkspaceResult[] Items,
    [property: JsonRequired] long? NextSequence);

public static class PortableViewContract
{
    public const int MaximumViews = 4;
    public const int IdleSeconds = 1800;
    public const int MaximumPageSize = 64;
    public const int MaximumPageBytes = 8 * 1024 * 1024;

    public static void Validate(PortableViewSession request)
    {
        ArgumentNullException.ThrowIfNull(request);
        PortableWorkspaceProtocol.SavedId(request.ViewId);
        if (!PortableWorkspaceContract.Identifier(request.JobId)) throw Invalid();
    }

    public static void Validate(PortableViewPageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Validate(new PortableViewSession(request.ViewId, request.JobId));
        if (request.AfterSequence < 0 || request.PageSize is < 1 or > MaximumPageSize ||
            request.Filter is { } filter && (filter.Length > 1024 || filter.Contains('\0') || !PreviewLayoutContract.WellFormed(filter)))
            throw Invalid();
    }

    public static void Validate(PortableWorkspaceView view, string savedId)
    {
        if (view is null || view.IdleSeconds != IdleSeconds) throw Invalid();
        PortableWorkspaceProtocol.SavedId(view.ViewId);
        PortableWorkspaceProtocol.ValidateReceipt(view.Saved, savedId);
        if (view.SearchCaptions is { } captions && (captions.Count != view.Saved.Sessions.Length ||
            view.Saved.Sessions.Any(session => !captions.TryGetValue(session.JobId, out var caption) || !PortableSearchCaption.IsValid(caption))))
            throw Invalid();
    }

    public static void Validate(PortableViewPage page, PortableViewPageRequest request, long boundary)
    {
        Validate(request);
        if (page is null || page.ViewId != request.ViewId || page.JobId != request.JobId ||
            page.AfterSequence != request.AfterSequence || page.IncludeHistory != request.IncludeHistory || page.Filter != request.Filter ||
            boundary < request.AfterSequence || page.StoredCount < 0 || page.StoredCount > PortableWorkspaceContract.MaximumRecords ||
            page.Items is null || page.Items.Length > request.PageSize || page.Items.LongLength > page.StoredCount)
            throw Invalid();
        var previous = request.AfterSequence;
        foreach (var result in page.Items)
        {
            if (result is null || !Enum.IsDefined(result.Role) || !request.IncludeHistory && result.Role != PortableResultRole.Snapshot ||
                result.Item is not { } item || item.JobId != request.JobId || item.Sequence <= previous || item.Sequence > boundary ||
                !PortableWorkspaceContract.Identifier(item.Id) || string.IsNullOrWhiteSpace(item.Path) || !PreviewLayoutContract.WellFormed(item.Path) ||
                request.Filter is { Length: > 0 } filter && !item.DisplayPath.Contains(filter, StringComparison.OrdinalIgnoreCase))
                throw Invalid();
            PortableAnnotations.ValidateEntry(result);
            previous = item.Sequence;
        }
        if (page.NextSequence is { } next && (page.Items.Length == 0 || next != previous)) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("已保存会话的只读视图身份或分页无法确认。");
}
