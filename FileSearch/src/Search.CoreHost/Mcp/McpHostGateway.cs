using System.IO.Pipes;
using System.Text.Json;
using Search.Application;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.CoreHost;

// Composition root for an opt-in future Host integration. No production
// listener instantiates it yet. Owner loss must cancel the control channels and
// await CloseAndDrainAsync; the caller owns all long-lived listener tasks.
internal sealed class McpHostGateway : IDisposable
{
    private readonly McpSessionRegistry registry;
    private readonly McpSessionCredentials sessions;
    private readonly McpDesktopAuthority authority;
    private readonly SemaphoreSlim controls = new(4, 4);
    private readonly SemaphoreSlim deliveries = new(4, 4);
    private readonly Func<McpDesktopApproval, CancellationToken, Task<IMcpAuthorizationScope>> validateApproval;
    private readonly McpScopeQuarantine quarantine;
    private readonly Func<string, CancellationToken, Task<JobInfo>> readJob;
    private readonly Func<PageRequest, CancellationToken, ResultPage>? queryResults;
    private readonly Func<string, string, long, CancellationToken, ResultItem?>? readItem;
    private readonly McpCursorProtector cursors = new();

    internal McpHostGateway(ReadOnlySpan<byte> desktopSeed,
        Func<McpDesktopApproval, CancellationToken, Task<IMcpAuthorizationScope>> validateApproval,
        Func<string, CancellationToken, Task<JobInfo>> readJob,
        Func<PageRequest, CancellationToken, ResultPage>? queryResults = null,
        Func<string, string, long, CancellationToken, ResultItem?>? readItem = null)
    {
        this.validateApproval = validateApproval ?? throw new ArgumentNullException(nameof(validateApproval));
        this.readJob = readJob ?? throw new ArgumentNullException(nameof(readJob));
        this.queryResults = queryResults;
        this.readItem = readItem;
        registry = new McpSessionRegistry(); sessions = new McpSessionCredentials(registry);
        sessions.DisableAndDrainAsync().GetAwaiter().GetResult(); // New gateways start disabled.
        authority = new McpDesktopAuthority(desktopSeed, sessions);
        quarantine = new McpScopeQuarantine(() => _ = authority.CloseAndDrainAsync());
    }

    internal async Task ControlAsync(NamedPipeServerStream pipe, RpcRequest request, CancellationToken token)
    {
        if (!controls.Wait(0)) throw new McpAccessDeniedException();
        try { await McpSessionControl.RunAsync(pipe, request, sessions, token).ConfigureAwait(false); }
        finally { controls.Release(); }
    }

    internal Task<RpcRequest> AuthenticateAsync(Stream stream, RpcRequest request, CancellationToken token) =>
        McpSecureRequest.AuthenticateAsync(stream, request, sessions, token);

    internal async Task<object> DispatchAsync(RpcRequest request, CancellationToken token) => request.Command switch
    {
        "mcpCapabilities" => Capabilities(request.Payload.Deserialize<McpCapabilitiesRequest>(Protocol.Json)?.ConnectionId ?? throw new McpAccessDeniedException()),
        "mcpGuardedStatus" => await registry.ReadStatusAsync(request.Payload.Deserialize<McpStatusRequest>(Protocol.Json)!, readJob, token).ConfigureAwait(false),
        "mcpSharedSearches" => registry.ReadShared(request.Payload.Deserialize<McpSharedSearchRequest>(Protocol.Json)!),
        "mcpResults" => ReadResults(request.Payload.Deserialize<McpResultRequest>(Protocol.Json)!, token),
        "mcpDetails" => ReadDetails(request.Payload.Deserialize<McpDetailsRequest>(Protocol.Json)!, token),
        "mcpValidateRevision" => registry.ValidateRevision(request.Payload.Deserialize<McpRevisionRequest>(Protocol.Json)!),
        _ => throw new McpAccessDeniedException()
    };

    private McpCapabilities Capabilities(string key)
    {
        var capabilities = registry.Capabilities(key);
        return capabilities with { CanReadContent = capabilities.Enabled && sessions.CanReadContent(key) };
    }

    private McpResultPageReply ReadResults(McpResultRequest request, CancellationToken token)
    {
        if (request is null || queryResults is null) throw new McpAccessDeniedException();
        var grant = new McpRevisionRequest(request.ConnectionId, request.Revision, request.ScopeId);
        var page = McpResultPageReader.ReadProtected(sessions, cursors, grant, request.JobId, request.Cursor,
            request.PageSize, queryResults, token, request.Filter, request.Extension, request.View, request.Folders, request.RuleIds);
        return new McpResultPageReply(registry, grant, page);
    }

    private McpResultDetailsReply ReadDetails(McpDetailsRequest request, CancellationToken token)
    {
        if (request is null || readItem is null) throw new McpAccessDeniedException();
        var grant = new McpRevisionRequest(request.ConnectionId, request.Revision, request.ScopeId);
        var details = McpResultDetailsReader.Read(sessions, grant, request.JobId, request.ItemId, request.Sequence,
            request.RuleOffset, request.PositionOffset, request.PageSize, readItem, token);
        return new McpResultDetailsReply(registry, grant, details);
    }

    internal Task DeliveryAsync(Stream stream, RpcRequest request, CancellationToken token) =>
        McpLeaseRpcSession.RunAsync((NamedPipeServerStream)stream, request, registry, deliveries, token);

    internal Task<object> AdminAsync(Stream stream, RpcRequest request, CancellationToken token) =>
        McpDesktopAdminProtocol.HandleAsync(stream, request, authority, ValidateScopeAsync, quarantine, token);

    private async Task<IMcpAuthorizationScope> ValidateScopeAsync(McpDesktopApproval approval, CancellationToken token)
    {
        try { return await validateApproval(approval, token).ConfigureAwait(false); }
        catch (McpCleanupUncertainException error) { quarantine.MarkUncertain(error); throw; }
    }

    internal async Task SpecialAsync(Stream stream, RpcRequest request, CancellationToken token)
    {
        if (request.Command == "mcpOpenSession")
        {
            await ControlAsync((NamedPipeServerStream)stream, request, token).ConfigureAwait(false);
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(65));
        var result = await AdminAsync(stream, request, deadline.Token).ConfigureAwait(false);
        await Frames.WriteAsync(stream, new RpcResponse(request.RequestId, true, JsonSerializer.SerializeToElement(result, Protocol.Json)), deadline.Token).ConfigureAwait(false);
    }

    internal Task CloseAndDrainAsync() => quarantine.AfterDrainAsync(authority.CloseAndDrainAsync());

    public void Dispose()
    {
        // Semaphore disposal is intentionally left to process teardown: in-flight
        // control/delivery handlers may still own slots while drains are pending.
        authority.Dispose(); sessions.Dispose(); cursors.Dispose();
    }
}
