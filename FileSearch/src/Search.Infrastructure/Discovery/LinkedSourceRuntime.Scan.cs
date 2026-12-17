using Search.Application;
using Search.Contracts;
using SharedLeaseDraft;

namespace Search.Infrastructure.Discovery;

public sealed partial class LinkedSourceRuntime
{
    public async Task RunAsync(string jobId, ScanRequest request, Func<Task> checkpoint, Action revoked,
        Func<DiscoveredResource, Task> ordinary, Func<ContentReadSession, Task> linked, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(checkpoint); ArgumentNullException.ThrowIfNull(revoked);
        ArgumentNullException.ThrowIfNull(ordinary); ArgumentNullException.ThrowIfNull(linked);
        token.ThrowIfCancellationRequested();
        using var authorization = authorizations.AcquireForExecution(jobId, request);
        using var cancel = token.Register(() =>
        {
            try { authorizations.Revoke(jobId); }
            catch (Exception error) { lock (gate) closeFailure ??= error; }
        });
        try
        {
            SharedReaderLease configured;
            lock (gate) configured = !closing && assets is not null ? assets : throw new IOException("链接可信资产未配置。");
            var selection = LinkedScanSelectionContract.Copy(request.LinkedScan!);
            var preparation = LinkedScanPreparation.Freeze(request, selection);
            var scope = authorization.Scope;
            using var revokeStop = scope.Lifetime.Register(revoked);
            var found = await ReparseDiscoveryWalk.DiscoverAsync(preparation, scope, configured, checkpoint).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // Ordinary sources keep their existing no-follow discovery and filters; only the
            // explicit link intent is removed for this module-internal legacy branch.
            await foreach (var resource in new FileDiscovery().EnumerateAsync(request with { LinkedScan = null }, token).ConfigureAwait(false))
            {
                await checkpoint().ConfigureAwait(false); scope.Lifetime.ThrowIfCancellationRequested();
                if (resource.Excluded && found.ExpandedLinks.Contains(resource.Path)) continue;
                if (resource.Error is null && !resource.Excluded && !resource.IsDirectory && !found.OrdinaryPaths.Contains(resource.Path))
                    throw new IOException("普通文件集合在发现阶段变化，不能把链接任务标记完整。");
                await ordinary(resource).ConfigureAwait(false);
            }
            var options = new TextReadOptions(request.TextEncoding, request.TextLineEndings);
            foreach (var candidate in found.LinkedCandidates)
            {
                await checkpoint().ConfigureAwait(false); token.ThrowIfCancellationRequested();
                if (candidate.Size > selection.MaximumBufferedBytes) throw new IOException("链接候选超过完整读取容量，任务未完成。");
                var reads = candidate.Size == 0 ? 1 : checked((int)((candidate.Size + 65535) / 65536) * 2);
                await using var session = await scope.OpenCandidateTextAsync(configured, candidate, checked(candidate.Size * 2),
                    reads, selection.MaximumBufferedBytes, TimeSpan.FromSeconds(selection.WorkerTimeoutSeconds), options).ConfigureAwait(false);
                scope.Lifetime.ThrowIfCancellationRequested();
                await linked(session).ConfigureAwait(false);
            }
        }
        finally { authorizations.Revoke(jobId); } // A completed/stopped scan cannot leave ambient approval behind.
    }
}
