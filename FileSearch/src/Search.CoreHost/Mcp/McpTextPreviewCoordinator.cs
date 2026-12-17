using System.Runtime.Versioning;
using Search.Application;
using Search.Contracts;
using Search.Infrastructure.Files;
using Search.Infrastructure.Reading;
using Search.Infrastructure.Runtime;
using Search.Infrastructure.WindowsSandbox;

namespace Search.CoreHost;

// Internal prototype only. The caller owns the trusted private worker assets,
// output lease and response validation. Unsupported encodings/formats fail closed.
[SupportedOSPlatform("windows")]
internal static class McpTextPreviewCoordinator
{
    internal static async Task<SandboxTextSlice> ReadAsync(McpSessionCredentials sessions, McpRevisionRequest authorization,
        string jobId, string itemId, long sequence, long offset, int characters,
        Func<string, string, long, CancellationToken, ResultItem?> read, string workerAssets, string scratchRoot,
        ISourceReadLimiter limiter, TimeSpan timeout, CancellationToken token, LocalContentReader? productionReader = null)
    {
        ArgumentNullException.ThrowIfNull(sessions); ArgumentNullException.ThrowIfNull(authorization); ArgumentNullException.ThrowIfNull(read);
        if (!McpIdentity.IsValid(jobId) || !McpIdentity.IsValid(itemId) || sequence <= 0 || offset < 0 || characters is < 1 or > 65536)
            throw new ArgumentException("正文请求无效。");
        var (work, approved) = sessions.BeginScopedWork(authorization.ConnectionId, jobId, authorization.Revision, authorization.ScopeId, requireContent: true);
        McpHistoryRootsLease.ResultLease? held = null; SandboxProcess? sandbox = null; WorkerReservation? reservation = null;
        var owner = (object?)productionReader ?? new object(); var acquiring = false; var scopeReleased = true; var workerReleased = true;
        Exception? operationFailure = null; Exception? cleanupFailure = null; SandboxTextSlice? result = null; var reservationCleanupFailed = false;
        void RecordCleanup(Exception error) => cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error);
        try
        {
            if (approved is not McpApprovalPathScope scope || sequence > scope.BoundaryFor(jobId)) throw new McpAccessDeniedException();
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token, work.Token);
            stopping.Token.ThrowIfCancellationRequested();
            var item = read(jobId, itemId, sequence, stopping.Token);
            if (item is null || item.JobId != jobId || item.Id != itemId || item.Sequence != sequence || item.IsDirectory ||
                item.Coverage != ReadCoverage.Complete || item.Provider != "text" || item.Size is < 0 or > 64L * 1024 * 1024 ||
                item.SourceHash is not { Length: 64 } || !item.SourceHash.All(Uri.IsHexDigit)) throw new IOException("正文来源无法确认。");
            acquiring = true; held = scope.OpenResult(item); acquiring = false; held.Verify();
            workerReleased = false; reservation = WorkerReservation.Acquire(needsStaging: productionReader is not null, readerOwner: owner);
            var (assets, scratch) = productionReader is null
                ? (ReaderWorkerAssets.Standalone(workerAssets), scratchRoot)
                : await productionReader.BorrowMcpWorkerAssetsAsync(reservation, stopping.Token).ConfigureAwait(false);
            var executable = LocalSourcePathPolicy.Validate(Path.Combine(assets.Directory, "Search.ReadWorker.exe"));
            sandbox = new SandboxProcess(scratch, reservation, restrictChildProcesses: true);
            assets.GrantTo(sandbox);
            acquiring = true; var source = held.OpenVerifiedFileCopy(); acquiring = false;
            result = await sandbox.RunPacedTextProbeAsync(executable, source, item.Size, item.SourceHash,
                offset, characters, limiter, timeout, stopping.Token).ConfigureAwait(false);
            stopping.Token.ThrowIfCancellationRequested(); held.Verify(); scope.Verify();
        }
        catch (Exception error)
        {
            if (acquiring && !McpHistorySourceCoordinator.AcquisitionCleanupConfirmed(error)) scopeReleased = false;
            var scan = ReaderFaultPolicy.ScanSessionFault(error);
            if (McpHistorySourceCoordinator.ContainsUncertainCleanup(error) || scan.Fatal is not null || scan.Incomplete) scopeReleased = false;
            operationFailure = error;
        }
        finally
        {
            try { sandbox?.Dispose(); } catch (Exception error) { scopeReleased = false; RecordCleanup(error); }
            if (productionReader is not null && reservation is not null)
                try { reservation.CompleteStaging(true); } catch (Exception error) { reservationCleanupFailed = true; RecordCleanup(error); }
            try { reservation?.Dispose(); } catch (Exception error) { reservationCleanupFailed = true; RecordCleanup(error); }
            try { workerReleased = !reservationCleanupFailed && !WorkerReservation.HasOutstanding(owner); } catch (Exception error) { workerReleased = false; RecordCleanup(error); }
            try { held?.Dispose(); } catch (Exception error) { scopeReleased = false; RecordCleanup(error); }
            if (scopeReleased && workerReleased) try { work.ConfirmFinished(); } catch (Exception error) { RecordCleanup(error); }
        }
        if (cleanupFailure is not null)
        {
            ReaderFaultPolicy.ThrowReadCleanupFailure(operationFailure, cleanupFailure, token);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }
        if (operationFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(operationFailure).Throw();
        return result ?? throw new IOException("正文读取结果无法确认。");
    }
}
