using System.Text.Json;
using Search.Application;
using Search.Contracts;

namespace Search.CoreHost;

// Not routed by the production listener yet. The caller must bound the whole
// header/proof read and dispatch only the returned request to the MCP boundary.
internal static class McpSecureRequest
{
    internal static async Task<RpcRequest> AuthenticateAsync(Stream stream, RpcRequest request,
        McpSessionCredentials credentials, CancellationToken token)
    {
        if (request.ProtocolVersion != Protocol.Version || string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > 128)
            throw new InvalidDataException("AI 请求无效。");
        var allowed = request.Command switch
        {
            "mcpSecureCapabilities" => new[] { "connectionId" },
            "mcpSecureStatus" => new[] { "connectionId", "jobId" },
            "mcpSecureSharedSearches" => new[] { "connectionId", "revision", "offset", "pageSize", "scopeId" },
            "mcpSecureResults" => new[] { "connectionId", "jobId", "revision", "scopeId", "cursor", "pageSize", "filter", "extension", "view", "folders", "ruleIds" },
            "mcpSecureDetails" => new[] { "connectionId", "jobId", "revision", "scopeId", "itemId", "sequence", "ruleOffset", "positionOffset", "pageSize" },
            "mcpSecureValidateRevision" or "mcpSecureBeginDelivery" => new[] { "connectionId", "revision", "scopeId" },
            _ => throw new McpAccessDeniedException()
        };
        if (request.Payload.ValueKind != JsonValueKind.Object) throw new InvalidDataException("AI 请求无效。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in request.Payload.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw new InvalidDataException("AI 请求无效。");
        if (!request.Payload.TryGetProperty("connectionId", out var labelValue) || labelValue.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("AI 请求无效。");
        var label = labelValue.GetString();
        if (!McpIdentity.IsValid(label)) throw new InvalidDataException("AI 请求无效。");
        var key = await McpProofAuthentication.ReadAsync(stream, label!, credentials, token).ConfigureAwait(false);
        object mapped;
        string command;
        switch (request.Command)
        {
            case "mcpSecureCapabilities":
                command = "mcpCapabilities"; mapped = new McpCapabilitiesRequest(key); break;
            case "mcpSecureStatus":
                var status = request.Payload.Deserialize<McpStatusRequest>(Protocol.Json) ?? throw new InvalidDataException("AI 请求无效。");
                if (!McpIdentity.IsValid(status.JobId)) throw new InvalidDataException("AI 请求无效。");
                command = "mcpGuardedStatus"; mapped = status with { ConnectionId = key }; break;
            case "mcpSecureSharedSearches":
                var list = request.Payload.Deserialize<McpSharedSearchRequest>(Protocol.Json) ?? throw new InvalidDataException("AI 请求无效。");
                if (list.Offset is < 0 or > 1000 || list.PageSize is < 1 or > 100 || list.Revision < 0 || list.ScopeId == Guid.Empty ||
                    (list.Revision is null) != (list.ScopeId is null) || list.Offset > 0 && list.Revision is null)
                    throw new InvalidDataException("AI 请求无效。");
                command = "mcpSharedSearches"; mapped = list with { ConnectionId = key }; break;
            case "mcpSecureResults":
                var results = request.Payload.Deserialize<McpResultRequest>(Protocol.Json) ?? throw new InvalidDataException("AI 请求无效。");
                if (!McpIdentity.IsValid(results.JobId) || results.Revision < 0 || results.ScopeId == Guid.Empty ||
                    results.PageSize is < 1 or > 100 || results.Cursor is { Length: > 43800 } ||
                    results.Filter is { Length: > 1024 } || results.Extension is { Length: > 64 } || !Enum.IsDefined(results.View) ||
                    results.Filter is not null && !PreviewLayoutContract.WellFormed(results.Filter) ||
                    results.Extension is not null && !PreviewLayoutContract.WellFormed(results.Extension) ||
                    results.Folders is { Length: > 8 } || results.Folders is not null && results.Folders.Any(path => string.IsNullOrWhiteSpace(path) || path.Length > 4096 || !PreviewLayoutContract.WellFormed(path)) ||
                    results.RuleIds is { Length: > 32 } || results.RuleIds is not null && results.RuleIds.Any(id => !McpIdentity.IsValid(id)) ||
                    !seen.Contains("jobId") || !seen.Contains("revision") || !seen.Contains("scopeId"))
                    throw new InvalidDataException("AI 请求无效。");
                command = "mcpResults"; mapped = results with { ConnectionId = key }; break;
            case "mcpSecureDetails":
                var detail = request.Payload.Deserialize<McpDetailsRequest>(Protocol.Json) ?? throw new InvalidDataException("AI 请求无效。");
                if (!McpIdentity.IsValid(detail.JobId) || !McpIdentity.IsValid(detail.ItemId) || detail.Revision < 0 || detail.ScopeId == Guid.Empty ||
                    detail.Sequence <= 0 || detail.RuleOffset < 0 || detail.PositionOffset < 0 || detail.PageSize is < 1 or > 100 ||
                    !seen.Contains("jobId") || !seen.Contains("itemId") || !seen.Contains("sequence") || !seen.Contains("revision") || !seen.Contains("scopeId"))
                    throw new InvalidDataException("AI 请求无效。");
                command = "mcpDetails"; mapped = detail with { ConnectionId = key }; break;
            default:
                var revision = request.Payload.Deserialize<McpRevisionRequest>(Protocol.Json) ?? throw new InvalidDataException("AI 请求无效。");
                if (revision.Revision < 0 || revision.ScopeId == Guid.Empty || !seen.Contains("revision") || !seen.Contains("scopeId"))
                    throw new InvalidDataException("AI 请求无效。");
                command = request.Command == "mcpSecureBeginDelivery" ? "mcpBeginDelivery" : "mcpValidateRevision";
                mapped = revision with { ConnectionId = key }; break;
        }
        return new RpcRequest(command, request.RequestId, JsonSerializer.SerializeToElement(mapped, Protocol.Json), request.ProtocolVersion);
    }
}
