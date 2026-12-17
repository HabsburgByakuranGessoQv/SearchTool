using Search.Client;
using Search.Contracts;
using Search.Mcp;

if (args.Length != 4 || args[0] != "--data" || args[2] != "--connection" || !McpIdentity.IsValid(args[3]))
{ Console.Error.WriteLine("需要明确指定本机软件实例和连接标识。"); return 2; }
try
{
    var data = LocalEndpoint.ValidateDataDirectory(args[1]);
    var client = new SearchClient(data);
    McpControlSession? session = null;
    using var handshake = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    try { session = await McpControlSession.OpenAsync(LocalEndpoint.Name(data), args[3], handshake.Token); }
    catch (Exception error) when (error is not OutOfMemoryException) { }
    if (session is null)
    {
        // Disabled or unavailable Host: keep the harmless capability handshake,
        // but no legacy request can create an authorization.
        await McpAdapter.RunWithLeaseAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), args[3],
            token => client.McpCapabilitiesAsync(args[3], token), client.McpStatusAsync, client.McpSharedSearchesAsync,
            client.McpBeginDeliveryAsync, CancellationToken.None);
    }
    else
    {
        await using (session)
        using (var stopping = new CancellationTokenSource())
        {
            var approval = session.WaitForApprovalAsync(stopping.Token);
            var secured = new McpSecureClient(LocalEndpoint.Name(data), session);
            async Task<McpCapabilities> Capabilities(CancellationToken token)
            {
                if (!approval.IsCompletedSuccessfully || session.Ended.IsCompleted) return new(false, false, "disabled");
                return await secured.CapabilitiesAsync(args[3], token).ConfigureAwait(false);
            }
            try
            {
                await McpAdapter.RunWithLeaseAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), args[3],
                    Capabilities, secured.StatusAsync, secured.SharedSearchesAsync, secured.BeginDeliveryAsync, CancellationToken.None,
                    approval, session.Ended, secured.ResultsAsync, secured.DetailsAsync);
            }
            finally
            {
                stopping.Cancel();
                try { await approval.ConfigureAwait(false); } catch (Exception error) when (error is not OutOfMemoryException) { }
            }
        }
    }
    return 0;
}
catch (Exception error) when (error is not OutOfMemoryException)
{ Console.Error.WriteLine("MCP 连接已结束或请求无法处理。请检查软件是否已启动及本地授权。"); return 1; }
