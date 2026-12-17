using System.Runtime.Versioning;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Files;

// Dormant acquisition primitive. The caller must retain this object for the
// authorization lifetime, verify it before use, and release it only after all
// related work and output drain. readJob must return a stable trusted store
// snapshot. This does not authorize individual result items.
[SupportedOSPlatform("windows")]
internal sealed class McpApprovalPathScope : IMcpAuthorizationScope
{
    private readonly object gate = new();
    private readonly McpPinnedPath.RootAnchor[] anchors;
    private readonly Dictionary<string, McpHistoryRootsLease> jobs;
    private readonly Dictionary<string, long> boundaries;
    private bool disposed;

    private McpApprovalPathScope(McpPinnedPath.RootAnchor[] anchors, Dictionary<string, McpHistoryRootsLease> jobs, Dictionary<string, long> boundaries)
    { this.anchors = anchors; this.jobs = jobs; this.boundaries = boundaries; }

    internal static McpApprovalPathScope Open(IReadOnlyList<string> roots, IReadOnlyList<string> jobIds,
        Func<string, CancellationToken, JobInfo?> readJob, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(roots); ArgumentNullException.ThrowIfNull(jobIds); ArgumentNullException.ThrowIfNull(readJob);
        if (roots.Count is < 1 or > 32 || jobIds.Count is < 1 or > 1000) throw new ArgumentException("授权范围无效。");
        var rootSnapshot = roots.ToArray(); var jobSnapshot = jobIds.ToArray();
        if (rootSnapshot.Length is < 1 or > 32 || jobSnapshot.Length is < 1 or > 1000 || rootSnapshot.Any(string.IsNullOrWhiteSpace) ||
            jobSnapshot.Any(id => !McpIdentity.IsValid(id)) || jobSnapshot.Distinct(StringComparer.Ordinal).Count() != jobSnapshot.Length)
            throw new ArgumentException("授权范围无效。");
        var anchors = new List<McpPinnedPath.RootAnchor>(); var scopes = new Dictionary<string, McpHistoryRootsLease>(StringComparer.Ordinal);
        var boundaries = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            foreach (var root in rootSnapshot) { token.ThrowIfCancellationRequested(); anchors.Add(McpPinnedPath.OpenRoot(root)); }
            var totalPaths = 0;
            foreach (var id in jobSnapshot)
            {
                token.ThrowIfCancellationRequested();
                var job = readJob(id, token);
                if (job is null || job.Id != id || job.Request?.Roots is null || job.Request.ExcludedRoots is null)
                    throw new IOException("历史任务或范围无法确认。");
                totalPaths = checked(totalPaths + job.Request.Roots.Length + job.Request.ExcludedRoots.Length);
                if (totalPaths > 256) throw new IOException("授权范围过大，请减少一次选择的任务。");
                scopes.Add(id, McpHistoryRootsLease.OpenForJob(job, job.LastSequence, anchors));
                boundaries.Add(id, job.LastSequence);
            }
            var result = new McpApprovalPathScope(anchors.ToArray(), scopes, boundaries);
            result.Verify(); token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception error)
        {
            McpAcquisitionCleanup.DisposeAll(scopes.Values.Reverse().Cast<IDisposable>()
                .Concat(anchors.AsEnumerable().Reverse()), error);
            throw;
        }
    }

    internal long BoundaryFor(string jobId)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Verify();
            return boundaries.TryGetValue(jobId, out var boundary) ? boundary : throw new IOException("历史任务未授权。");
        }
    }

    public void Verify()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            foreach (var anchor in anchors) anchor.VerifyLive();
            foreach (var scope in jobs.Values) scope.Verify();
        }
    }

    // The caller must resolve item from the trusted store and retain a source-work
    // lease until the returned handle is released. The fixed approval boundary is
    // enforced by the job scope, not supplied by the remote client.
    internal McpHistoryRootsLease.ResultLease OpenResult(ResultItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!jobs.TryGetValue(item.JobId, out var job)) throw new IOException("历史结果无法确认或未授权。");
            Verify();
            return job.OpenResult(item);
        }
    }

    internal McpHistoryRootsLease.ResultLease OpenFilterDirectory(string jobId, string path)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!jobs.TryGetValue(jobId, out var job)) throw new IOException("历史任务未授权。");
            Verify(); return job.OpenFilterDirectory(path);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            McpAcquisitionCleanup.DisposeAll(jobs.Values.Reverse().Cast<IDisposable>().Concat(anchors.Reverse()));
        }
    }
}
