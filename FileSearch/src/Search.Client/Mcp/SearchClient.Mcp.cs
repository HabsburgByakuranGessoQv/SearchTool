using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    internal Task<McpOutputLease> McpBeginDeliveryAsync(McpRevisionRequest request, CancellationToken token) =>
        McpOutputLease.OpenPipeAsync(LocalEndpoint.Name(dataDirectory), request, token);
    public Task<McpCapabilities> McpCapabilitiesAsync(CancellationToken token = default) =>
        CallAsync<McpCapabilities>("mcpCapabilities", new { }, token);
    public Task<McpCapabilities> McpCapabilitiesAsync(string connectionId, CancellationToken token = default)
    {
        if (!McpIdentity.IsValid(connectionId)) throw new ArgumentException("AI 连接标识无效。", nameof(connectionId));
        return CallAsync<McpCapabilities>("mcpCapabilities", new McpCapabilitiesRequest(connectionId), token);
    }
    public async Task<McpGuardedStatus> McpStatusAsync(McpStatusRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!McpIdentity.IsValid(request.ConnectionId) || !McpIdentity.IsValid(request.JobId))
            throw new ArgumentException("AI 任务状态请求无效。", nameof(request));
        var result = await CallAsync<McpGuardedStatus>("mcpGuardedStatus", request, token).ConfigureAwait(false);
        return ValidateMcpStatus(request, result);
    }
    internal static McpGuardedStatus ValidateMcpStatus(McpStatusRequest request, McpGuardedStatus result)
    {
        var status = result.Status;
        if (status is null || status.JobId != request.JobId || !Enum.IsDefined(status.Status) ||
            status.Discovered < 0 || status.Processed < 0 || status.Matches < 0 || status.Issues < 0 ||
            status.Undetermined < 0 || status.LastSequence < 0 || result.Revision < 0 || result.ScopeId == Guid.Empty)
            throw new InvalidDataException("AI 任务状态无法确认。");
        return result;
    }
    public async Task<McpSharedSearchPage> McpSharedSearchesAsync(McpSharedSearchRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!McpIdentity.IsValid(request.ConnectionId) || request.Offset is < 0 or > 1000 ||
            request.PageSize is < 1 or > 100 || request.Revision < 0 || request.ScopeId == Guid.Empty ||
            (request.Revision is null) != (request.ScopeId is null) ||
            request.Offset > 0 && (request.Revision is null || request.ScopeId is null))
            throw new ArgumentException("AI 任务列表请求无效。", nameof(request));
        var page = await CallAsync<McpSharedSearchPage>("mcpSharedSearches", request, token).ConfigureAwait(false);
        return ValidateMcpSharedSearches(request, page);
    }
    internal static McpSharedSearchPage ValidateMcpSharedSearches(McpSharedSearchRequest request, McpSharedSearchPage page)
    {
        if (page.JobIds is null || page.Total is < 0 or > 1000 || request.Offset > page.Total ||
            page.JobIds.Length != Math.Min(request.PageSize, page.Total - request.Offset) || page.Revision < 0 ||
            request.Revision is { } revision && page.Revision != revision || page.ScopeId == Guid.Empty ||
            request.ScopeId is { } scope && page.ScopeId != scope ||
            page.JobIds.Any(id => !McpIdentity.IsValid(id)) ||
            !page.JobIds.SequenceEqual(page.JobIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) ||
            page.NextOffset != (request.Offset + page.JobIds.Length < page.Total
                ? request.Offset + page.JobIds.Length : null))
            throw new InvalidDataException("AI 任务列表无法确认。");
        return page;
    }
    public async Task<bool> McpValidateRevisionAsync(McpRevisionRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!McpIdentity.IsValid(request.ConnectionId) || request.Revision < 0 || request.ScopeId == Guid.Empty)
            throw new ArgumentException("AI 授权版本无效。", nameof(request));
        if (!await CallAsync<bool>("mcpValidateRevision", request, token).ConfigureAwait(false))
            throw new InvalidDataException("AI 授权状态无法确认。");
        return true;
    }
}
