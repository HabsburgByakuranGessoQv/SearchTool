using System.Threading.Channels;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private JobInfo CopyLive(JobInfo info) => Copy(info with
    {
        PassProgress = runs.TryGetValue(info.Id, out var run)
            ? new(run.PassCandidates, run.PassProcessed, run.DiscoveryCompleted) : null
    });

    private async Task ProduceImmediateAsync(Run run, Channel<BufferedItem<DiscoveredResource>> resources)
    {
        try
        {
            var slots = run.ImmediateSlots ?? throw new InvalidOperationException("立即检查的工作槽未初始化。");
            await using var source = EnumerateSourceAsync(run, run.Cancellation.Token).GetAsyncEnumerator(run.Cancellation.Token);
            while (true)
            {
                await WaitForResumeAsync(run).ConfigureAwait(false);
                await slots.WaitAsync(run.Cancellation.Token).ConfigureAwait(false);
                var admission = new WorkerAdmission(slots);
                var handedOff = false;
                ByteBudget.Lease? bytes = null;
                try
                {
                    // Reserve an available reader before advancing discovery, not after prefetching a file.
                    await WaitForResumeAsync(run).ConfigureAwait(false);
                    if (!await source.MoveNextAsync().ConfigureAwait(false)) { DiscoveryFinished(run); break; }
                    lock (gate) run.PassCandidates = checked(run.PassCandidates + 1);
                    await WaitForResumeAsync(run).ConfigureAwait(false);
                    bytes = await run.Buffers.Candidates.AcquireAsync(BufferCharge.Discovered(source.Current), run.Cancellation.Token).ConfigureAwait(false);
                    await resources.Writer.WriteAsync(new(source.Current, bytes, admission), run.Cancellation.Token).ConfigureAwait(false);
                    bytes = null;
                    handedOff = true;
                    lock (gate) run.Discovered++;
                }
                finally
                {
                    bytes?.Dispose();
                    if (!handedOff) admission.Dispose();
                }
            }
        }
        catch (OperationCanceledException error) when (run.Cancellation.IsCancellationRequested) { RememberDiscoveryCleanup(run, error); }
        catch (Exception error) { Fail(run, error); }
        finally { resources.Writer.TryComplete(); }
    }

    private async Task CollectDeferredAsync(Run run)
    {
        var spool = new CandidateSpool();
        run.Candidates = spool;
        await using (var source = EnumerateSourceAsync(run, run.Cancellation.Token).GetAsyncEnumerator(run.Cancellation.Token))
        {
            while (true)
            {
                await WaitForResumeAsync(run).ConfigureAwait(false);
                if (!await source.MoveNextAsync().ConfigureAwait(false)) break;
                var resource = source.Current;
                await WaitForResumeAsync(run).ConfigureAwait(false);
                if (!resource.IsDirectory && spool.IsOwnedPath(resource.Path)) continue;
                using var bytes = await run.Buffers.Candidates.AcquireAsync(BufferCharge.Discovered(resource), run.Cancellation.Token).ConfigureAwait(false);
                await spool.AppendAsync(resource, run.Cancellation.Token).ConfigureAwait(false);
                lock (gate)
                {
                    run.PassCandidates = checked(run.PassCandidates + 1);
                    run.Discovered++;
                }
            }
        }
        await spool.SealAsync(run.Cancellation.Token).ConfigureAwait(false);
        DiscoveryFinished(run);
    }

    private async Task ReplayDeferredAsync(Run run, Channel<BufferedItem<DiscoveredResource>> resources)
    {
        try
        {
            await foreach (var resource in run.Candidates!.ReadAllAsync(run.Cancellation.Token).ConfigureAwait(false))
            {
                await WaitForResumeAsync(run).ConfigureAwait(false);
                var bytes = await run.Buffers.Candidates.AcquireAsync(BufferCharge.Discovered(resource), run.Cancellation.Token).ConfigureAwait(false);
                var handedOff = false;
                try
                {
                    await resources.Writer.WriteAsync(new(resource, bytes), run.Cancellation.Token).ConfigureAwait(false);
                    handedOff = true;
                }
                finally { if (!handedOff) bytes.Dispose(); }
            }
        }
        catch (OperationCanceledException error) when (run.Cancellation.IsCancellationRequested) { RememberDiscoveryCleanup(run, error); }
        catch (Exception error) { Fail(run, error); }
        finally { resources.Writer.TryComplete(); }
    }

    private void DiscoveryFinished(Run run)
    {
        lock (gate)
        {
            run.Cancellation.Token.ThrowIfCancellationRequested();
            run.DiscoveryCompleted = true;
        }
    }

    private async ValueTask CloseCandidateSpoolAsync(Run run)
    {
        if (run.Candidates is not { } spool) return;
        try { await spool.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error)
        {
            lock (gate)
            {
                run.Failure ??= "扫描临时文件未能关闭，请检查磁盘空间和文件夹权限。";
                if (run.StorageFailure is { } primary && !ReferenceEquals(primary, error))
                    primary.Data["CandidateSpoolCleanupFailure"] = error;
            }
        }
    }

    private sealed class WorkerAdmission(SemaphoreSlim slots) : IDisposable
    {
        private SemaphoreSlim? owner = slots;
        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Release();
    }

    private sealed partial class Run
    {
        public long PassCandidates, PassProcessed;
        public bool DiscoveryCompleted;
        public CandidateSpool? Candidates;
    }
}
