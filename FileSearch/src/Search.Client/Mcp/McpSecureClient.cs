using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

// Internal transport only. Callers must still validate response DTOs and use a
// delivery lease before writing authorized data to the external MCP stream.
[SupportedOSPlatform("windows")]
internal sealed class McpSecureClient(string pipeName, McpControlSession session)
{
    internal Task<McpCapabilities> CapabilitiesAsync(string connectionId, CancellationToken token) =>
        CallAsync<McpCapabilities>("mcpSecureCapabilities", new McpCapabilitiesRequest(connectionId), token);

    internal async Task<McpGuardedStatus> StatusAsync(McpStatusRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!McpIdentity.IsValid(request.ConnectionId) || !McpIdentity.IsValid(request.JobId)) throw new ArgumentException("AI 任务状态请求无效。");
        var result = await CallAsync<McpGuardedStatus>("mcpSecureStatus", request, token).ConfigureAwait(false);
        return SearchClient.ValidateMcpStatus(request, result);
    }

    internal async Task<McpSharedSearchPage> SharedSearchesAsync(McpSharedSearchRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!McpIdentity.IsValid(request.ConnectionId) || request.Offset is < 0 or > 1000 || request.PageSize is < 1 or > 100 ||
            request.Revision < 0 || request.ScopeId == Guid.Empty || (request.Revision is null) != (request.ScopeId is null) ||
            request.Offset > 0 && request.Revision is null) throw new ArgumentException("AI 任务列表请求无效。");
        var page = await CallAsync<McpSharedSearchPage>("mcpSecureSharedSearches", request, token).ConfigureAwait(false);
        return SearchClient.ValidateMcpSharedSearches(request, page);
    }

    internal Task<McpOutputLease> BeginDeliveryAsync(McpRevisionRequest request, CancellationToken token) =>
        McpOutputLease.OpenSecurePipeAsync(pipeName, request, session, token);

    internal async Task<McpResultPage> ResultsAsync(McpResultRequest request, CancellationToken token)
    {
        if (request is null || !McpIdentity.IsValid(request.ConnectionId) || !McpIdentity.IsValid(request.JobId) ||
            request.Revision < 0 || request.ScopeId == Guid.Empty || request.PageSize is < 1 or > 100 || request.Cursor is { Length: > 43800 } ||
            request.Filter is { Length: > 1024 } || request.Extension is { Length: > 64 } || !Enum.IsDefined(request.View) ||
            request.Filter is not null && !PreviewLayoutContract.WellFormed(request.Filter) ||
            request.Extension is not null && !PreviewLayoutContract.WellFormed(request.Extension) ||
            request.Folders is { Length: > 8 } || request.Folders is not null && request.Folders.Any(path => string.IsNullOrWhiteSpace(path) || path.Length > 4096 || !PreviewLayoutContract.WellFormed(path)) ||
            request.RuleIds is { Length: > 32 } || request.RuleIds is not null && request.RuleIds.Any(id => !McpIdentity.IsValid(id)))
            throw new ArgumentException("AI 结果请求无效。");
        var page = await CallAsync<McpResultPage>("mcpSecureResults", request, token).ConfigureAwait(false);
        if (page.Items is null || page.Items.Length > request.PageSize || page.Boundary < 0 ||
            page.Revision != request.Revision || page.ScopeId != request.ScopeId || page.NextCursor is { Length: > 43800 } ||
            page.Items.Any(item => item is null || !McpIdentity.IsValid(item.Id) || item.Sequence <= 0 || item.Sequence > page.Boundary ||
                string.IsNullOrEmpty(item.Name) || item.Name.Length > 1024 || Path.IsPathRooted(item.Name) ||
                item.Name.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0 || item.Size < 0 || item.MatchCount < 0 ||
                !Enum.IsDefined(item.Match) || !Enum.IsDefined(item.Coverage)))
            throw new InvalidDataException("AI 结果页无法确认。");
        return page;
    }

    internal async Task<McpDetails> DetailsAsync(McpDetailsRequest request, CancellationToken token)
    {
        if (request is null || !McpIdentity.IsValid(request.ConnectionId) || !McpIdentity.IsValid(request.JobId) ||
            !McpIdentity.IsValid(request.ItemId) || request.Revision < 0 || request.ScopeId == Guid.Empty || request.Sequence <= 0 ||
            request.RuleOffset < 0 || request.PositionOffset < 0 || request.PageSize is < 1 or > 100)
            throw new ArgumentException("AI 匹配详情请求无效。");
        var result = await CallAsync<McpDetails>("mcpSecureDetails", request, token).ConfigureAwait(false);
        if (result.ItemId != request.ItemId || result.Sequence != request.Sequence || result.Revision != request.Revision || result.ScopeId != request.ScopeId ||
            !Enum.IsDefined(result.Match) || !Enum.IsDefined(result.Coverage) || result.MatchCount < 0 || result.Rules is null || result.Positions is null ||
            result.SavedRuleTotal < request.RuleOffset || result.SavedPositionTotal < request.PositionOffset ||
            result.Rules.Length > request.PageSize || result.Positions.Length > request.PageSize ||
            result.Rules.Length != Math.Min(request.PageSize, result.SavedRuleTotal - request.RuleOffset) ||
            result.Positions.Length != Math.Min(request.PageSize, result.SavedPositionTotal - request.PositionOffset) ||
            result.Rules.Any(rule => rule is null || rule.Id is null || rule.Id.Length != 0 && !McpIdentity.IsValid(rule.Id) || !Enum.IsDefined(rule.Match) || rule.Count < 0) ||
            result.Positions.Any(position => position is null || position.Offset < 0 || position.Length < 0 || position.Offset > long.MaxValue - position.Length))
            throw new InvalidDataException("AI 匹配详情无法确认。");
        return result;
    }

    internal async Task<T> CallAsync<T>(string command, object payload, CancellationToken token)
    {
        if (command is not ("mcpSecureCapabilities" or "mcpSecureStatus" or "mcpSecureSharedSearches" or "mcpSecureResults" or "mcpSecureDetails" or "mcpSecureValidateRevision"))
            throw new ArgumentException("AI 请求不受支持。", nameof(command));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(65));
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var id = Guid.NewGuid().ToString("N");
        try
        {
            await pipe.ConnectAsync(3000, deadline.Token).ConfigureAwait(false);
            if (!session.MatchesServer(pipe)) throw new IOException("扫描组件已变化，请重新连接。");
            await Frames.WriteAsync(pipe, new RpcRequest(command, id, JsonSerializer.SerializeToElement(payload, Protocol.Json)), deadline.Token).ConfigureAwait(false);
            await session.WriteProofAsync(pipe, deadline.Token).ConfigureAwait(false);
            var response = await Frames.ReadAsync<RpcResponse>(pipe, deadline.Token).ConfigureAwait(false);
            if (!session.MatchesServer(pipe) || response.RequestId != id || response.WaitingForReadBudget || response.ReadingProgress)
                throw new InvalidDataException("AI 响应无法确认。");
            if (!response.Ok) throw new SearchServiceException(response.Error ?? "AI 请求未完成。", response.ErrorCode);
            if (response.Error is not null || response.ErrorCode is not null) throw new InvalidDataException("AI 响应无法确认。");
            return response.Payload.Deserialize<T>(Protocol.Json) ?? throw new InvalidDataException("AI 响应为空。");
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        { throw new OperationCanceledException(error.Message, error, token); }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        { throw new TimeoutException("AI 请求等待超时。", error); }
        catch (JsonException error) { throw new InvalidDataException("AI 响应无法读取。", error); }
    }
}
