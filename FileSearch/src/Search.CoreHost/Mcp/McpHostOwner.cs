using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Search.Client;
using Search.Application;
using Search.Contracts;

namespace Search.CoreHost;

// Dormant owner binding. The production Host must start this only from an
// inherited channel belonging to the desktop that launched that exact Host.
internal sealed class McpHostOwner : IAsyncDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationTokenSource access = new();
    private readonly Stream input;
    private readonly Task observation;
    private Task? close;
    private readonly object gate = new();

    private McpHostOwner(Stream input, McpHostGateway gateway, bool standardInput = false)
    {
        this.input = input;
        Gateway = gateway;
        observation = ObserveAsync(input, standardInput);
    }

    internal McpHostGateway Gateway { get; }
    internal CancellationToken AccessToken => access.Token;
    internal Task Completion => observation;

    // Control and desktop administration follow owner loss. Already admitted
    // delivery leases keep the Host token so they can confirm or cancel output.
    internal async Task SpecialAsync(Stream stream, RpcRequest request, CancellationToken hostToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(hostToken, access.Token);
        await Gateway.SpecialAsync(stream, request, linked.Token).ConfigureAwait(false);
    }

    internal static async Task<McpHostOwner> OpenAsync(Stream input,
        Func<McpDesktopApproval, CancellationToken, Task<IMcpAuthorizationScope>> validateApproval,
        Func<string, CancellationToken, Task<JobInfo>> readJob, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var seed = await McpDesktopSeedChannel.ReadAsync(input, deadline.Token).ConfigureAwait(false);
        try { return new McpHostOwner(input, new McpHostGateway(seed, validateApproval, readJob)); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    internal static async Task<McpHostOwner> OpenStandardInputAsync(
        Func<McpDesktopApproval, CancellationToken, Task<IMcpAuthorizationScope>> validateApproval,
        Func<string, CancellationToken, Task<JobInfo>> readJob,
        Func<PageRequest, CancellationToken, ResultPage> queryResults,
        Func<string, string, long, CancellationToken, ResultItem?> readItem, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var input = Console.OpenStandardInput();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var seed = await McpDesktopSeedChannel.ReadStandardInputAsync(input, deadline.Token).ConfigureAwait(false);
        try { return new McpHostOwner(input, new McpHostGateway(seed, validateApproval, readJob, queryResults, readItem), standardInput: true); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    private async Task ObserveAsync(Stream input, bool standardInput)
    {
        Exception? failure = null;
        try
        {
            if (standardInput)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                await McpDesktopSeedChannel.ObserveStandardInputEndAsync(stopping.Token).ConfigureAwait(false);
            }
            else await McpDesktopSeedChannel.ObserveEndAsync(input, stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (stopping.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException) { failure = error; }
        try { access.Cancel(); }
        catch (Exception error) when (error is not OutOfMemoryException) { failure = failure is null ? error : new AggregateException(failure, error); }
        try { await Gateway.CloseAndDrainAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException) { failure = failure is null ? error : new AggregateException(failure, error); }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    public ValueTask DisposeAsync()
    {
        lock (gate) return new ValueTask(close ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        Exception? failure = null;
        try { stopping.Cancel(); }
        catch (Exception error) when (error is not OutOfMemoryException) { failure = error; }
        try { input.Dispose(); }
        catch (Exception error) when (error is not OutOfMemoryException) { failure = failure is null ? error : new AggregateException(failure, error); }
        try { await observation.ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException) { failure = failure is null ? error : new AggregateException(failure, error); }
        finally { Gateway.Dispose(); access.Dispose(); stopping.Dispose(); }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
