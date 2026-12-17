using System.Runtime.ExceptionServices;
using Search.Infrastructure.Runtime;

namespace SharedLeaseDraft;

// False means retained; the implementation alone determines which steps are safe to retry.
internal interface IReaderAssetLease { string Path { get; } string? SourceManifestSha256 => null; bool TryRelease(); }

internal sealed class SharedReaderLease(Func<CancellationToken, Task<IReaderAssetLease>> initialize)
{
    private readonly object gate = new();
    private readonly Func<CancellationToken, Task<IReaderAssetLease>> factory = initialize ?? throw new ArgumentNullException(nameof(initialize));
    private Task? cancellation;
    private Task<bool>? releaseAttempt;
    private Initialization? pending;
    private IReaderAssetLease? asset;
    private Exception? initializationFailure, cleanupFailure;
    private string? path;
    private int borrowers;
    private bool closing, closed, releaseUncertain;
    internal Exception? CleanupFailure { get { lock (gate) return cleanupFailure; } }

    private sealed class Initialization
    {
        internal readonly TaskCompletionSource<Exception?> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly CancellationTokenSource Stop = new();
        internal int Waiters;
        internal bool Finishing, Abandoned;
        internal Task? Cancellation;
    }

    // Opportunistic reuse of a fully established lease. Never invoke the
    // factory, join a pending preparation, or borrow an uncertain asset.
    // The returned borrow has the same lifetime as a normal BorrowAsync.
    internal BorrowedLease? TryBorrowReady(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (closing || asset is null || pending is not null || initializationFailure is not null ||
                releaseUncertain || cleanupFailure is not null) return null;
            var borrow = new BorrowedLease(this, path!, asset.SourceManifestSha256);
            borrowers++;
            return borrow;
        }
    }

    internal async Task<BorrowedLease> BorrowAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Initialization? start = null;
            Initialization batch;
            lock (gate)
            {
                if (closing) throw new ObjectDisposedException(nameof(SharedReaderLease));
                token.ThrowIfCancellationRequested();
                if (initializationFailure is not null)
                {
                    ThrowFatalOrIncomplete(initializationFailure);
                    throw new InvalidOperationException("Asset initialization requires cleanup.", initializationFailure);
                }
                if (asset is not null) { var borrow = new BorrowedLease(this, path!, asset.SourceManifestSha256); borrowers++; return borrow; }
                if (pending is null) start = pending = new Initialization();
                batch = pending;
                batch.Waiters++;
            }
            if (start is not null) _ = InitializeAsync(start);
            Exception? failure;
            try { failure = await batch.Completion.Task.WaitAsync(token).ConfigureAwait(false); }
            finally
            {
                lock (gate)
                {
                    if (--batch.Waiters == 0 && ReferenceEquals(pending, batch) && !batch.Finishing)
                    {
                        batch.Abandoned = true;
                        batch.Cancellation ??= batch.Stop.CancelAsync();
                    }
                }
            }
            if (failure is OperationCanceledException && batch.Abandoned && !token.IsCancellationRequested)
                continue; // A new caller can retry an initialization abandoned by earlier callers.
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            lock (gate)
            {
                if (closing) throw new ObjectDisposedException(nameof(SharedReaderLease));
                token.ThrowIfCancellationRequested();
                if (asset is null) throw new InvalidOperationException("Asset initialization did not publish a lease.");
                var borrow = new BorrowedLease(this, path!, asset.SourceManifestSha256);
                borrowers++;
                return borrow;
            }
        }
    }

    private async Task InitializeAsync(Initialization batch)
    {
        await Task.Yield();
        IReaderAssetLease? created = null;
        string? createdPath = null;
        Exception? failure = null;
        try
        {
            lock (gate) { if (closing) throw new ObjectDisposedException(nameof(SharedReaderLease)); }
            created = await factory(batch.Stop.Token).ConfigureAwait(false) ?? throw new InvalidOperationException("No asset lease returned.");
            createdPath = created.Path;
            if (string.IsNullOrWhiteSpace(createdPath)) throw new InvalidOperationException("Empty asset path.");
        }
        // Signal every waiter even when initialization throws a fatal exception.
        catch (Exception error) { failure = error; }
        Task? cancellationTask;
        var cancellationCleanupUnconfirmed = false;
        lock (gate) { batch.Finishing = true; cancellationTask = batch.Cancellation; }
        if (cancellationTask is not null)
        {
            try { await cancellationTask.ConfigureAwait(false); }
            catch (Exception error)
            {
                cancellationCleanupUnconfirmed = true;
                failure = failure is null ? error : new AggregateException(failure, error);
            }
        }
        try { batch.Stop.Dispose(); }
        catch (Exception error)
        {
            cancellationCleanupUnconfirmed = true;
            failure = failure is null ? error : new AggregateException(failure, error);
        }
        lock (gate)
        {
            pending = null;
            if (cancellationCleanupUnconfirmed && failure is not null)
            {
                cleanupFailure ??= failure;
                releaseUncertain = true;
            }
            if (created is not null) { asset = created; path = createdPath; initializationFailure = failure; }
            else if (failure is not null)
            {
                var inspection = ReaderFaultPolicy.ScanSessionFault(failure);
                if (cancellationCleanupUnconfirmed || inspection.Fatal is not null || inspection.Incomplete) initializationFailure = failure;
            }
        }
        batch.Completion.TrySetResult(failure);
    }

    // Closing is explicit and non-waiting; retry only what the lease declares safe.
    internal Task<bool> CloseAsync()
    {
        lock (gate)
        {
            if (closed) return Task.FromResult(true);
            if (!closing)
            {
                closing = true;
                // Closing and the last waiter share one cancellation task for this batch.
                cancellation = pending is { } batch && !batch.Finishing
                    ? (batch.Cancellation ??= batch.Stop.CancelAsync())
                    : pending?.Cancellation ?? Task.CompletedTask;
            }
            if (cancellation is null || !cancellation.IsCompleted || pending is not null || borrowers != 0)
                return Task.FromResult(false);
            if (!cancellation.IsCompletedSuccessfully)
            {
                cleanupFailure ??= (Exception?)cancellation.Exception ?? new OperationCanceledException("Reader initialization cancellation did not complete.");
                ThrowFatalOrIncomplete(cleanupFailure);
                return Task.FromResult(false);
            }
            if (releaseUncertain)
            {
                if (cleanupFailure is { } error) ThrowFatalOrIncomplete(error);
                return Task.FromResult(false);
            }
            if (asset is null)
            {
                if (initializationFailure is { } failure) ThrowFatalOrIncomplete(failure);
                closed = true;
                return Task.FromResult(true);
            }
            if (releaseAttempt is { } existing)
            {
                if (!existing.IsCompletedSuccessfully || existing.Result) return existing;
                // A returned false is retained and may be retried by the lease.
                releaseAttempt = null;
            }
            releaseAttempt = ReleaseAsync(asset);
            _ = releaseAttempt.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return releaseAttempt;
        }
    }

    private async Task<bool> ReleaseAsync(IReaderAssetLease candidate)
    {
        var outcome = await Task.Run(() => AttemptRelease(candidate)).ConfigureAwait(false);
        lock (gate)
        {
            if (outcome.Failure is not null)
            {
                cleanupFailure ??= outcome.Failure;
                releaseUncertain = true;
                ThrowFatalOrIncomplete(outcome.Failure);
                // An exception does not establish whether releasing the lease had any effect.
                return false;
            }
            if (!outcome.Released) return false;
            asset = null; path = null;
            if (initializationFailure is { } error) ThrowFatalOrIncomplete(error);
            closed = true;
            return true;
        }
    }

    private static (bool Released, Exception? Failure) AttemptRelease(IReaderAssetLease candidate)
    {
        try { return (candidate.TryRelease(), null); }
        catch (Exception error) { return (false, error); }
    }

    private static void ThrowFatalOrIncomplete(Exception error)
    {
        var inspection = ReaderFaultPolicy.ScanSessionFault(error);
        if (inspection.Fatal is not null) ExceptionDispatchInfo.Capture(inspection.Fatal).Throw();
        if (inspection.Incomplete) ExceptionDispatchInfo.Capture(error).Throw();
    }

    private void Return()
    {
        lock (gate)
        {
            if (borrowers <= 0) throw new InvalidOperationException("Borrow accounting failed.");
            borrowers--;
        }
    }

    internal sealed class BorrowedLease(SharedReaderLease owner, string path, string? sourceManifestSha256) : IDisposable
    {
        private readonly object borrowGate = new();
        private readonly SharedReaderLease parent = owner;
        private bool returned, returning;
        private Exception? returnFailure;
        private object? recipient;
        internal string? SourceManifestSha256 { get; } = sourceManifestSha256;
        internal string Path
        {
            get { lock (borrowGate) return returned || returning || returnFailure is not null ? throw new ObjectDisposedException(nameof(BorrowedLease)) : path; }
        }
        public void Dispose()
        {
            lock (borrowGate)
            {
                if (recipient is not null) throw new InvalidOperationException("Asset borrow belongs to its worker reservation.");
                ReturnCore();
            }
        }
        internal void TransferTo(object target)
        {
            ArgumentNullException.ThrowIfNull(target);
            lock (borrowGate)
            {
                if (returned || returning || returnFailure is not null || recipient is not null)
                    throw new InvalidOperationException("Asset borrow has already been returned or transferred.");
                recipient = target;
            }
        }
        internal void ReturnFrom(object target)
        {
            lock (borrowGate)
            {
                if (!ReferenceEquals(recipient, target)) throw new InvalidOperationException("Asset borrow owner mismatch.");
                ReturnCore();
            }
        }
        private void ReturnCore()
        {
            if (returned) return;
            if (returnFailure is not null) ExceptionDispatchInfo.Capture(returnFailure).Throw();
            if (returning) throw new InvalidOperationException("Asset borrow return is already in progress.");
            returning = true;
            try { parent.Return(); returned = true; }
            catch (Exception error) { returnFailure = error; throw; }
            finally { returning = false; }
        }
    }
}
