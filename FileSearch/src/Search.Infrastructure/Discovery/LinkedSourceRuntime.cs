using Search.Application;
using Search.Contracts;
using SharedLeaseDraft;

namespace Search.Infrastructure.Discovery;

/// <summary>One Host owner for current link grants. No startup restore or implicit grant.</summary>
public sealed partial class LinkedSourceRuntime : IDisposable, ILinkedScanRunner
{
    private readonly object gate = new();
    private readonly ReparseAuthorizationRegistry authorizations = new();
    private readonly CancellationTokenRegistration stopping;
    private bool closing;
    private Exception? closeFailure;
    private SharedReaderLease? assets;
    private Task<bool>? assetClose;

    public LinkedSourceRuntime(CancellationToken hostStopping)
    {
        stopping = hostStopping.Register(() =>
        {
            try { BeginClose(); }
            catch (Exception error) { lock (gate) closeFailure ??= error; }
        });
    }

    // Future explicit review endpoint only; unavailable capability cannot create an executable grant.
    public void GrantReviewed(string jobId, ScanRequest request, IReadOnlyList<string> explicitlyApprovedRoots)
    {
        LinkedScanSelectionContract.RequireAvailable(request);
        lock (gate)
        {
            if (closing) throw new IOException("链接授权组件正在关闭。");
            authorizations.Grant(jobId, request, explicitlyApprovedRoots);
        }
    }

    public bool Revoke(string jobId) => authorizations.Revoke(jobId);

    public void ConfigureAssets(Search.Infrastructure.Reading.LocalContentReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        lock (gate)
        {
            if (closing || assets is not null) throw new InvalidOperationException("链接资产供应不可覆盖或在关闭后配置。");
            assets = reader.CreateLinkedWorkerAssets(); // No source file/asset IO until an approved read.
        }
    }

    public async Task<ContentReadSession> ReopenAsync(string jobId, ScanRequest request,
        ResultItem item, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var authorization = authorizations.AcquireForExecution(jobId, request);
        ContentReadSession? session = null;
        try
        {
            SharedReaderLease configured;
            lock (gate) configured = !closing && assets is not null ? assets : throw new IOException("链接可信资产供应未配置或正在关闭。");
            session = await ReparseResultReopen.OpenAsync(authorization.Scope, configured, request, item, token).ConfigureAwait(false);
            return new ReparseAuthorizedSession(session, authorization);
        }
        catch (Exception failure)
        {
            try { if (session is not null) await session.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            finally { authorization.Dispose(); }
            throw;
        }
    }

    private void BeginClose()
    {
        lock (gate)
        {
            if (closing) return;
            closing = true;
            pendingStarts.Clear();
        }
        // Cancellation callbacks must not run under the runtime lock.
        try { authorizations.Dispose(); }
        catch (Exception error) { lock (gate) closeFailure ??= error; throw; }
    }

    public async Task<bool> CloseAsync()
    {
        BeginClose();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(3))
        {
            lock (gate) if (closeFailure is { } error) throw new IOException("链接授权撤销尚未确认。", error);
            if (authorizations.RetainedCount == 0 && ReparseWorkerConnection.RetainedCount == 0)
            {
                Task<bool>? release;
                lock (gate)
                {
                    if (assets is not null && (assetClose is null || assetClose.IsCompletedSuccessfully && !assetClose.Result))
                        assetClose = assets.CloseAsync(); // Retry only the lease's explicit retained/false result.
                    release = assetClose;
                }
                if (release is null) return true;
                try { return await release.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                catch (TimeoutException) { return false; } // Keep the same release task; never assume cancellation.
            }
            await Task.Delay(25).ConfigureAwait(false);
        }
        return false; // Never equate cancellation or timeout with an exited native worker.
    }

    public void Dispose()
    {
        BeginClose();
        lock (gate) if (closeFailure is { } error) throw new IOException("链接授权清理尚未确认。", error);
        if (authorizations.RetainedCount != 0 || ReparseWorkerConnection.RetainedCount != 0)
            throw new IOException("链接访问租约或原生进程尚未退出，保留Host资源。");
        lock (gate) if (assets is not null && (assetClose is not { IsCompletedSuccessfully: true } || !assetClose.Result))
            throw new IOException("链接可信资产借用仍未确认归还。");
        stopping.Dispose();
    }
}
