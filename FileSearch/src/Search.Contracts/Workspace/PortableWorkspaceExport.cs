using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableSessionExport(
    [property: JsonRequired] string JobId,
    [property: JsonRequired] long Boundary,
    [property: JsonRequired] ResultScopeKind SelectionKind,
    [property: JsonRequired] long ExpectedCount,
    [property: JsonRequired] ResultScopeReference? Scope,
    [property: JsonRequired] PageRequest Query,
    [property: JsonRequired] bool IncludeHistory,
    [property: JsonRequired] JsonElement? View)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IncludeAnnotations { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? AnnotationBoundary { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableWorkspaceExportCommand(
    [property: JsonRequired] string OperationId,
    [property: JsonRequired] PortableWorkspaceKind Kind,
    [property: JsonRequired] string ActiveJobId,
    [property: JsonRequired] PortableSessionExport[] Sessions)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PortableSearchGroup[]? SearchGroups { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableFinishedJob([property: JsonRequired] string JobId, [property: JsonRequired] DateTimeOffset Started)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PortableFinishedView? View { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableFinishedView([property: JsonRequired] PageRequest Query, [property: JsonRequired] long ExpectedCount);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableFinishedJobs([property: JsonRequired] string OperationId, [property: JsonRequired] PortableFinishedJob[] Jobs)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IncludeAnnotations { get; init; }
}

public static class PortableWorkspaceExportContract
{
    public const int MaximumMetadataBytes = 512 * 1024;

    public static void Validate(PortableFinishedJobs value)
    {
        ArgumentNullException.ThrowIfNull(value);
        PortableWorkspaceProtocol.SavedId(value.OperationId);
        if (value.Jobs is not { Length: > 0 and <= PortableWorkspaceContract.MaximumSessions } ||
            value.Jobs.Any(job => job is null || !PortableWorkspaceContract.Identifier(job.JobId) || job.Started == default) ||
            value.Jobs.Select(job => job.JobId).Distinct(StringComparer.Ordinal).Count() != value.Jobs.Length)
            throw new ArgumentException("请选择不同的已完成任务。");
        foreach (var job in value.Jobs)
        {
            if (job.View is not { } view) continue;
            var query = view.Query;
            if (!value.IncludeAnnotations || query is null || query.JobId != job.JobId || query.Boundary is not >= 0 ||
                query.Cursor is not null || view.ExpectedCount is < 0 or > PortableWorkspaceContract.MaximumRecords ||
                ResultAnnotationFilters.Copy(query.AnnotationFilter, requireBoundary: true) is null)
                throw new ArgumentException("使用标记筛选保存时，请保留相同标记边界的载荷。");
        }
    }

    public static PortableWorkspaceExportCommand Copy(PortableWorkspaceExportCommand value)
    {
        ArgumentNullException.ThrowIfNull(value);
        PortableWorkspaceProtocol.SavedId(value.OperationId);
        if (!Enum.IsDefined(value.Kind) || value.Sessions is not { Length: > 0 and <= PortableWorkspaceContract.MaximumSessions } ||
            value.Kind == PortableWorkspaceKind.Session && value.Sessions.Length != 1)
            throw Invalid();
        var jobs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in value.Sessions)
        {
            if (session is null || !PortableWorkspaceContract.Identifier(session.JobId) || !jobs.Add(session.JobId) ||
                session.Boundary < 0 || !Enum.IsDefined(session.SelectionKind) ||
                session.ExpectedCount < 0 || session.ExpectedCount > PortableWorkspaceContract.MaximumRecords ||
                session.Query is null || session.Query.JobId != session.JobId || session.Query.Boundary != session.Boundary ||
                (session.Scope is null) != (session.ExpectedCount == 0) ||
                session.View is { } view && view.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object)) throw Invalid();
            if (session.SelectionKind == ResultScopeKind.All &&
                (!string.IsNullOrEmpty(session.Query.Filter) || !string.IsNullOrWhiteSpace(session.Query.Extension) ||
                 session.Query.Extensions is { Length: > 0 } || session.Query.Folders is { Length: > 0 } ||
                 session.Query.RuleIds is { Length: > 0 } || session.Query.Range is not null || session.Query.TextFilters is { Length: > 0 } || session.Query.AnnotationFilter is not null || session.Query.IssueGroup is not null)) throw Invalid();
            IssueGroupFilter.Validate(session.Query.IssueGroup, session.Query.View);
            var annotationFilter = ResultAnnotationFilters.Copy(session.Query.AnnotationFilter, requireBoundary: true);
            if (session.AnnotationBoundary is < 0 || !session.IncludeAnnotations &&
                (session.AnnotationBoundary is not null || annotationFilter is not null) ||
                annotationFilter is not null && session.AnnotationBoundary is { } expected && expected != annotationFilter.Boundary)
                throw new ArgumentException("标记筛选需要保存相同标记时点的完整载荷，不能省略后保存。");
            if (session.Scope is { } scope)
            {
                _ = ResultScopeContract.CopyReference(scope);
                if (scope.SourceJobId != session.JobId || scope.Boundary != session.Boundary ||
                    scope.Kind != session.SelectionKind || scope.Count != session.ExpectedCount) throw Invalid();
            }
        }
        if (!jobs.Contains(value.ActiveJobId)) throw Invalid();
        _ = PortableSearchHistory.Copy(value.SearchGroups, jobs);
        // The input is a small metadata command, never an embedded result list.
        var encoded = PortableWorkspaceArchive.EncodeMetadata(value, MaximumMetadataBytes);
        if (encoded.Length > MaximumMetadataBytes) throw new ArgumentException("会话视图信息过大，请减少保存的视图或任务数量。");
        using var document = JsonDocument.Parse(encoded);
        return PortableWorkspaceProtocol.Read<PortableWorkspaceExportCommand>(document.RootElement);
    }

    public static void ValidateReceipt(PortableWorkspaceImportReceipt receipt, PortableWorkspaceExportCommand command)
    {
        PortableWorkspaceProtocol.ValidateReceipt(receipt, command.OperationId);
        if (command.Sessions.Any(session => session.Query.IssueGroup is not null) &&
            receipt.Integrity.Header.Format < PortableWorkspaceContract.IssueGroupFormat) throw Invalid();
        if (command.Sessions.Any(session => IssueGroupFilter.IsFailureDetail(session.Query.IssueGroup)) &&
            receipt.Integrity.Header.Format < PortableWorkspaceContract.FailureGroupFormat) throw Invalid();
        if (!PortableSearchHistory.Equivalent(receipt.Integrity.Header.SearchGroups, command.SearchGroups)) throw Invalid();
        if (receipt.Integrity.Header.Kind != command.Kind || receipt.Integrity.Header.ActiveJobId != command.ActiveJobId ||
            receipt.Sessions.Length != command.Sessions.Length) throw Invalid();
        var expected = command.Sessions.ToDictionary(session => session.JobId, StringComparer.Ordinal);
        foreach (var session in receipt.Sessions)
            if (!expected.TryGetValue(session.JobId, out var source) || session.IncludedCount != source.ExpectedCount ||
                session.SelectionKind != source.SelectionKind || session.IncludesHistory != source.IncludeHistory ||
                source.IncludeAnnotations != (session.AnnotationBoundary is not null) ||
                (source.AnnotationBoundary ?? source.Query.AnnotationFilter?.Boundary) is { } annotationBoundary && session.AnnotationBoundary != annotationBoundary)
                throw Invalid();
    }

    public static ResultScopeDefinition Definition(PortableSessionExport value)
    {
        var query = value.Query;
        var selected = value.SelectionKind == ResultScopeKind.Selected;
        var allChecks = query.View == ResultView.Legacy && query.IncludeAll && !query.IssuesOnly;
        return ResultScopeContract.CopyDefinition(new()
        {
            SourceJobId = value.JobId, Boundary = value.Boundary, Kind = value.SelectionKind, Count = value.ExpectedCount,
            View = selected || allChecks ? ResultView.All : query.View,
            Filter = selected ? null : query.Filter,
            Extensions = selected ? [] : (query.Extensions ?? []).Concat(string.IsNullOrWhiteSpace(query.Extension) ? [] : [query.Extension]).ToArray(),
            Folders = selected ? [] : query.Folders ?? [], RuleIds = selected ? [] : query.RuleIds ?? [],
            Range = selected ? null : query.Range, TextFilters = selected ? null : query.TextFilters,
            AnnotationFilter = selected ? null : ResultAnnotationFilters.Copy(query.AnnotationFilter, requireBoundary: true),
            IssueGroup = selected ? null : query.IssueGroup
        });
    }

    private static ArgumentException Invalid() => new("会话保存的任务、范围或当前视图无法确认。");
}
