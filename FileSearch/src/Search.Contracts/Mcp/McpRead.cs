using System.Text.Json.Serialization;

namespace Search.Contracts;

// No paths, query text, saved rules, errors or document content cross this initial boundary.
public sealed record McpCapabilities(bool Enabled, bool CanReadStatus, string State)
{
    public bool CanReadContent { get; init; }
}
public sealed record McpCapabilitiesRequest(string? ConnectionId);
public sealed record McpStatusRequest(string ConnectionId, string JobId);
public sealed record McpSharedSearchRequest(string ConnectionId, long? Revision = null, int Offset = 0, int PageSize = 50, Guid? ScopeId = null);
public sealed record McpRevisionRequest(string ConnectionId, long Revision, Guid ScopeId);
public sealed record McpSharedSearchPage([property: JsonRequired] string[] JobIds,
    [property: JsonRequired] long Revision, [property: JsonRequired] int Total,
    [property: JsonRequired] int? NextOffset, [property: JsonRequired] Guid ScopeId);
public sealed record McpSearchStatus([property: JsonRequired] string JobId, [property: JsonRequired] JobStatus Status,
    [property: JsonRequired] long Discovered, [property: JsonRequired] long Processed,
    [property: JsonRequired] long Matches, [property: JsonRequired] long Issues,
    [property: JsonRequired] long Undetermined, [property: JsonRequired] long LastSequence);
public sealed record McpGuardedStatus([property: JsonRequired] McpSearchStatus Status,
    [property: JsonRequired] long Revision, [property: JsonRequired] Guid ScopeId);
public sealed record McpResultRequest(string ConnectionId, string JobId, long Revision, Guid ScopeId, string? Cursor = null,
    int PageSize = 50, string? Filter = null, string? Extension = null, ResultView View = ResultView.Legacy,
    string[]? Folders = null, string[]? RuleIds = null);
public sealed record McpResultItem([property: JsonRequired] string Id, [property: JsonRequired] long Sequence,
    [property: JsonRequired] string Name, [property: JsonRequired] bool IsDirectory, [property: JsonRequired] long Size,
    [property: JsonRequired] MatchStatus Match, [property: JsonRequired] ReadCoverage Coverage,
    [property: JsonRequired] long MatchCount, [property: JsonRequired] bool CountComplete);
public sealed record McpResultPage([property: JsonRequired] McpResultItem[] Items, [property: JsonRequired] long Boundary,
    [property: JsonRequired] string? NextCursor, [property: JsonRequired] long Revision, [property: JsonRequired] Guid ScopeId);
public sealed record McpDetailsRequest(string ConnectionId, string JobId, long Revision, Guid ScopeId, string ItemId,
    long Sequence, int RuleOffset = 0, int PositionOffset = 0, int PageSize = 50);
public sealed record McpDetailRule([property: JsonRequired] string Id, [property: JsonRequired] MatchStatus Match,
    [property: JsonRequired] long Count, [property: JsonRequired] bool CountComplete);
public sealed record McpDetailPosition([property: JsonRequired] long Offset, [property: JsonRequired] int Length);
public sealed record McpDetails([property: JsonRequired] string ItemId, [property: JsonRequired] long Sequence,
    [property: JsonRequired] MatchStatus Match, [property: JsonRequired] ReadCoverage Coverage, [property: JsonRequired] long MatchCount,
    [property: JsonRequired] bool CountComplete, [property: JsonRequired] McpDetailRule[] Rules, [property: JsonRequired] int SavedRuleTotal,
    [property: JsonRequired] McpDetailPosition[] Positions, [property: JsonRequired] int SavedPositionTotal,
    [property: JsonRequired] long Revision, [property: JsonRequired] Guid ScopeId);
