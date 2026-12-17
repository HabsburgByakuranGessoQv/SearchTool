using System.Security.AccessControl;
using System.Runtime.Versioning;
using Search.Application;
using Search.Contracts;
using Search.Infrastructure.Persistence;
using Search.Infrastructure.Reading;
using Search.Infrastructure.Runtime;
using Search.Infrastructure.WindowsSandbox;

namespace Search.Infrastructure.Files;

// Internal composition only: there is no production RPC, grant creation or content
// output. The caller must provide a trusted private worker asset directory and roots.
[SupportedOSPlatform("windows")]
internal static class McpHistorySourceCoordinator
{
    internal static async Task VerifyAsync(McpSessionRegistry sessions, McpRevisionRequest authorization,
        SqliteResultStore store, string jobId, long boundary, string itemId, long sequence,
        IReadOnlyList<McpPinnedPath.RootAnchor> allowed, string workerAssets, string scratchRoot,
        ISourceReadLimiter limiter, TimeSpan timeout, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(authorization);
        var work = sessions.BeginSourceWork(authorization.ConnectionId, jobId, authorization.Revision, authorization.ScopeId);
        var scopeReleased = true; var scopeAcquisitionUncertain = false; var workerReleased = true;
        McpHistoryReader? history = null; McpHistoryReader.StoredResult? item = null;
        var owner = new object(); WorkerReservation? reservation = null; SandboxProcess? sandbox = null;
        Exception? operationFailure = null; Exception? cleanupFailure = null;
        void RecordCleanup(Exception error) => cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error);
        try
        {
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token, work.Token);
                stopping.Token.ThrowIfCancellationRequested();
                // Until the acquisition returns, its internal partial cleanup cannot be observed here.
                history = McpHistoryReader.Open(store, jobId, boundary, allowed, stopping.Token,
                    () => scopeAcquisitionUncertain = true);
                scopeAcquisitionUncertain = false;
                var resolved = history.ResolveResult(itemId, sequence, stopping.Token);
                scopeAcquisitionUncertain = true;
                item = history.OpenResolved(resolved, stopping.Token);
                scopeAcquisitionUncertain = false;
                var assets = LocalSourcePathPolicy.Validate(workerAssets);
                var executable = LocalSourcePathPolicy.Validate(Path.Combine(assets, "Search.ReadWorker.exe"));
                stopping.Token.ThrowIfCancellationRequested();
                workerReleased = false;
                reservation = WorkerReservation.Acquire(readerOwner: owner);
                sandbox = new SandboxProcess(scratchRoot, reservation, restrictChildProcesses: true);
                sandbox.Grant(assets, FileSystemRights.ReadAndExecute, directory: true);
                await item.VerifyPacedSourceHashAsync(sandbox, executable, limiter, timeout, stopping.Token).ConfigureAwait(false);
                stopping.Token.ThrowIfCancellationRequested();
                sessions.ValidateRevision(authorization);
                stopping.Token.ThrowIfCancellationRequested();
        }
        catch (Exception error)
        {
            // Expected acquisition failures have passed the managed cleanup path;
            // a cleanup uncertainty or an unexpected failure remains unresolved.
            if (scopeAcquisitionUncertain && AcquisitionCleanupConfirmed(error))
                scopeAcquisitionUncertain = false;
            var scan = ReaderFaultPolicy.ScanSessionFault(error);
            if (ContainsUncertainCleanup(error) || scan.Fatal is not null || scan.Incomplete) scopeReleased = false;
            operationFailure = error;
        }
        finally
        {
            try { sandbox?.Dispose(); } catch (Exception error) { RecordCleanup(error); }
            try { reservation?.Dispose(); } catch (Exception error) { RecordCleanup(error); }
            try { workerReleased = !WorkerReservation.HasOutstanding(owner); } catch (Exception error) { workerReleased = false; RecordCleanup(error); }
            try { item?.Dispose(); } catch (Exception error) { scopeReleased = false; RecordCleanup(error); }
            try { history?.Dispose(); } catch (Exception error) { scopeReleased = false; RecordCleanup(error); }
            if (scopeAcquisitionUncertain) scopeReleased = false;
            // An uncertain cleanup retains the source lease and blocks false revocation completion.
            if (scopeReleased && workerReleased)
                try { work.ConfirmFinished(); } catch (Exception error) { RecordCleanup(error); }
        }
        if (cleanupFailure is not null)
        {
            ReaderFaultPolicy.ThrowReadCleanupFailure(operationFailure, cleanupFailure, token);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }
        if (operationFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(operationFailure).Throw();
    }

    internal static bool AcquisitionCleanupConfirmed(Exception error)
        => !ContainsUncertainCleanup(error) && error is (IOException or ArgumentException or UnauthorizedAccessException or OperationCanceledException);

    internal static bool ContainsUncertainCleanup(Exception error)
    {
        var pending = new Stack<Exception>(); var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Push(error);
        while (pending.TryPop(out var current))
        {
            if (!seen.Add(current)) continue;
            if (seen.Count > 64 || current is McpCleanupUncertainException) return true;
            if (current is AggregateException aggregate)
            {
                foreach (var child in aggregate.InnerExceptions)
                {
                    if (pending.Count + seen.Count >= 64) return true;
                    pending.Push(child);
                }
            }
            else if (current.InnerException is { } inner) pending.Push(inner);
        }
        return false;
    }
}
