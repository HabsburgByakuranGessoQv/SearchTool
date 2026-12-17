using Search.Contracts;
using Search.Application;
using Search.Infrastructure.Persistence;
using Search.Infrastructure.Reading;
using Search.Infrastructure.WindowsSandbox;

namespace Search.Infrastructure.Files;

// Dormant prototype. A session grant, source identity, output lease and revocation
// coordination are still required before this may serve MCP requests.
internal sealed class McpHistoryReader : IDisposable
{
    private readonly SqliteResultStore store;
    private readonly McpHistoryRootsLease scope;
    private readonly string jobId;
    private readonly long boundary;
    private readonly object resolutionProof = new();
    private bool disposed;

    private McpHistoryReader(SqliteResultStore store, McpHistoryRootsLease scope, string jobId, long boundary)
    { this.store = store; this.scope = scope; this.jobId = jobId; this.boundary = boundary; }

    internal static McpHistoryReader Open(SqliteResultStore store, string jobId, long boundary,
        IReadOnlyList<McpPinnedPath.RootAnchor> allowed, CancellationToken token, Action? beforeScopeAcquisition = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (!McpIdentity.IsValid(jobId) || boundary < 0) throw Denied();
        token.ThrowIfCancellationRequested();
        var job = ((IResultStore)store).GetJob(jobId, token);
        if (job is null || job.Id != jobId) throw Denied();
        token.ThrowIfCancellationRequested();
        beforeScopeAcquisition?.Invoke();
        var scope = McpHistoryRootsLease.OpenForJob(job, boundary, allowed);
        try { token.ThrowIfCancellationRequested(); return new(store, scope, jobId, boundary); }
        catch (Exception error) { McpAcquisitionCleanup.DisposeAll([scope], error); throw; }
    }

    internal StoredResult OpenResult(string itemId, long sequence, CancellationToken token)
        => OpenResolved(ResolveResult(itemId, sequence, token), token);

    // Store lookup acquires no source path; callers can distinguish a missing record
    // from a path acquisition whose partial cleanup has not yet been proven.
    internal sealed class ResolvedResult
    {
        private readonly McpHistoryReader owner;
        private readonly ResultItem item;
        internal ResolvedResult(McpHistoryReader owner, ResultItem item, object proof)
        {
            if (!ReferenceEquals(proof, owner.resolutionProof)) throw Denied();
            this.owner = owner; this.item = item;
        }
        internal ResultItem ForOwner(McpHistoryReader expected)
            => ReferenceEquals(owner, expected) ? item : throw Denied();
    }

    internal ResolvedResult ResolveResult(string itemId, long sequence, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!McpIdentity.IsValid(itemId) || sequence <= 0 || sequence > boundary) throw Denied();
        token.ThrowIfCancellationRequested();
        var item = store.GetItemAtBoundary(jobId, itemId, sequence, boundary, token);
        if (item is null || item.Id != itemId || item.JobId != jobId || item.Sequence != sequence) throw Denied();
        return new(this, item, resolutionProof);
    }

    internal StoredResult OpenResolved(ResolvedResult resolved, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var item = resolved?.ForOwner(this) ?? throw Denied();
        if (item is null || item.JobId != jobId || !McpIdentity.IsValid(item.Id) || item.Sequence <= 0 || item.Sequence > boundary) throw Denied();
        token.ThrowIfCancellationRequested();
        var lease = scope.OpenResult(item);
        try { token.ThrowIfCancellationRequested(); return new(lease, item.Id, item.Sequence, item.SourceHash, item.Size, item.Coverage); }
        catch (Exception error) { McpAcquisitionCleanup.DisposeAll([lease], error); throw; }
    }

    internal sealed class StoredResult(McpHistoryRootsLease.ResultLease lease, string id, long sequence, string? sourceHash, long size, ReadCoverage coverage) : IDisposable
    {
        internal (string ItemId, long Sequence) Reference()
        { lease.Verify(); return (id, sequence); }
        internal void VerifySmallSourceHash()
        {
            if (coverage is not (ReadCoverage.Complete or ReadCoverage.Partial)) throw Denied();
            lease.VerifySmallSourceHash(sourceHash, size);
        }
        // Diagnostic only: this binds a trusted stored version and held scope to a
        // supervised digest, but does not authorize or return file contents.
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        internal async Task VerifyPacedSourceHashAsync(SandboxProcess sandbox, string executable,
            ISourceReadLimiter limiter, TimeSpan timeout, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(sandbox);
            if (coverage is not (ReadCoverage.Complete or ReadCoverage.Partial) || sourceHash is not { Length: 64 } ||
                !sourceHash.All(Uri.IsHexDigit) || size is < 0 or > 64L * 1024 * 1024)
                throw Denied();
            token.ThrowIfCancellationRequested();
            var copy = lease.OpenVerifiedFileCopy();
            await sandbox.RunPacedHashProbeAsync(executable, copy, size, sourceHash, limiter, timeout, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lease.Verify();
            token.ThrowIfCancellationRequested();
        }
        public void Dispose() => lease.Dispose();
    }

    public void Dispose() { if (disposed) return; disposed = true; scope.Dispose(); }
    private static IOException Denied() => new("历史结果无法确认或未授权。");
}
