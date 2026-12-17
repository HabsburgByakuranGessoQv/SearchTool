using Search.Contracts;

namespace Search.Infrastructure.Files;

// A necessary root check, not a complete authorization for a historical job.
// Result scopes and external sources need separate proofs before production use.
internal sealed class McpHistoryRootsLease : IDisposable
{
    private readonly List<IDisposable> leases;
    private readonly List<IDisposable> exclusions;
    private readonly List<McpPinnedPath.RootAnchor> exclusionAnchors;
    private readonly McpPinnedPath.RootAnchor[] allowed;
    private readonly bool includeSubfolders;
    private readonly SearchTarget target;
    private readonly string? jobId;
    private readonly long boundary;
    private bool disposed;

    private McpHistoryRootsLease(List<IDisposable> leases, List<IDisposable> exclusions, List<McpPinnedPath.RootAnchor> exclusionAnchors, McpPinnedPath.RootAnchor[] allowed, bool includeSubfolders,
        SearchTarget target, string? jobId, long boundary)
    { this.leases = leases; this.exclusions = exclusions; this.exclusionAnchors = exclusionAnchors; this.allowed = allowed; this.includeSubfolders = includeSubfolders; this.target = target;
        this.jobId = jobId; this.boundary = boundary; }

    internal static McpHistoryRootsLease Open(ScanRequest request, IReadOnlyList<McpPinnedPath.RootAnchor> allowed) =>
        OpenCore(request, allowed, null, 0);

    // The job and boundary must come from the trusted store, never the MCP client.
    internal static McpHistoryRootsLease OpenForJob(JobInfo job, long boundary, IReadOnlyList<McpPinnedPath.RootAnchor> allowed)
    {
        if (job is null || !McpIdentity.IsValid(job.Id) || !Enum.IsDefined(job.Status) || job.Request is null ||
            boundary < 0 || job.LastSequence < boundary) throw Denied();
        return OpenCore(job.Request, allowed, job.Id, boundary);
    }

    private static McpHistoryRootsLease OpenCore(ScanRequest request, IReadOnlyList<McpPinnedPath.RootAnchor> allowed,
        string? jobId, long boundary)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(allowed);
        if (request.ResultScope is not null || request.ExcludedRoots is null || request.ExcludedRoots.Length > 32 ||
            request.ExcludedRoots.Any(string.IsNullOrWhiteSpace) ||
            request.Roots is null || request.Roots.Length is < 1 or > 32 ||
            allowed.Count is < 1 or > 32 || !Enum.IsDefined(request.Target) || request.Roots.Any(string.IsNullOrWhiteSpace) || allowed.Any(anchor => anchor is null))
            throw Denied();
        RejectUnverifiedSources(request);
        var leases = new List<IDisposable>();
        var exclusions = new List<IDisposable>();
        var exclusionAnchors = new List<McpPinnedPath.RootAnchor>();
        try
        {
            foreach (var root in request.Roots)
                leases.Add(OpenAllowed(root));
            // Exclusions do not grant access. Pin external exclusions separately so
            // they can still be enforced without broadening the allowed roots.
            foreach (var exclusion in request.ExcludedRoots)
            {
                try { exclusions.Add(OpenAllowed(exclusion)); }
                catch (IOException) { exclusions.Add(OpenExternalExclusion(exclusion)); }
            }
            return new(leases, exclusions, exclusionAnchors, allowed.ToArray(), request.IncludeSubfolders, request.Target, jobId, boundary);

            IDisposable OpenExternalExclusion(string path)
            {
                McpPinnedPath.RootAnchor anchor;
                var directory = true;
                try { anchor = McpPinnedPath.OpenRoot(path); }
                catch (IOException)
                {
                    directory = false;
                    anchor = McpPinnedPath.OpenRoot(Path.GetDirectoryName(path) ?? throw Denied());
                }
                IDisposable? pinned = null;
                try
                {
                    pinned = directory ? anchor.OpenDirectory(path) : anchor.OpenRead(path);
                    exclusionAnchors.Add(anchor);
                    return pinned;
                }
                catch (Exception error)
                {
                    McpAcquisitionCleanup.DisposeAll(pinned is null ? [anchor] : [pinned, anchor], error);
                    throw;
                }
            }

            IDisposable OpenAllowed(string path)
            {
                IDisposable? admitted = null;
                foreach (var anchor in allowed)
                {
                    try { admitted = anchor.OpenDirectory(path); }
                    catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { }
                    if (admitted is null)
                        try { admitted = anchor.OpenRead(path); }
                        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { }
                    if (admitted is not null) break;
                }
                return admitted ?? throw Denied();
            }
        }
        catch (Exception error)
        {
            McpAcquisitionCleanup.DisposeAll(exclusions.AsEnumerable().Reverse().Concat(exclusionAnchors.AsEnumerable().Reverse()).Concat(leases.AsEnumerable().Reverse()), error);
            throw;
        }
    }

    // The caller must obtain the result from the trusted store at the fixed boundary;
    // this check is only about its current filesystem object and authorized roots.
    internal ResultLease OpenResult(ResultItem item)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (item is null || jobId is null || !McpIdentity.IsValid(item.Id) || item.JobId != jobId ||
            item.Sequence <= 0 || item.Sequence > boundary || string.IsNullOrWhiteSpace(item.Path) ||
            item.IsDirectory && target == SearchTarget.Files || !item.IsDirectory && target == SearchTarget.Folders) throw Denied();
        Verify();
        foreach (var anchor in allowed)
        {
            IDisposable? candidate = null;
            try
            {
                candidate = item.IsDirectory ? anchor.OpenDirectory(item.Path) : anchor.OpenRead(item.Path);
                var result = new ResultLease(this, candidate);
                result.Verify();
                return result;
            }
            catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
            { if (candidate is not null) McpAcquisitionCleanup.DisposeAll([candidate], error); }
            catch (Exception error)
            { if (candidate is not null) McpAcquisitionCleanup.DisposeAll([candidate], error); throw; }
        }
        throw Denied();
    }

    // Folder filters must be an existing directory inside this job's retained
    // roots and outside its exclusions. The caller holds the lease through query.
    internal ResultLease OpenFilterDirectory(string path)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (jobId is null || string.IsNullOrWhiteSpace(path)) throw Denied();
        Verify();
        foreach (var anchor in allowed)
        {
            IDisposable? candidate = null;
            try
            {
                candidate = anchor.OpenDirectory(path);
                var result = new ResultLease(this, candidate); result.Verify(); return result;
            }
            catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
            { if (candidate is not null) McpAcquisitionCleanup.DisposeAll([candidate], error); }
            catch (Exception error)
            { if (candidate is not null) McpAcquisitionCleanup.DisposeAll([candidate], error); throw; }
        }
        throw Denied();
    }

    internal sealed class ResultLease(McpHistoryRootsLease owner, IDisposable candidate) : IDisposable
    {
        private bool disposed;
        internal void Verify()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            owner.Verify();
            var contained = false;
            foreach (var root in owner.leases)
            {
                contained = (root, candidate) switch
                {
                    (McpPinnedPath directoryFile, McpPinnedPath resultFile) => directoryFile.SameFile(resultFile),
                    (McpPinnedPath.DirectoryLease directory, McpPinnedPath resultFile) => directory.Contains(resultFile, owner.includeSubfolders),
                    (McpPinnedPath.DirectoryLease directory, McpPinnedPath.DirectoryLease resultDirectory) => directory.Contains(resultDirectory, owner.includeSubfolders),
                    _ => false
                };
                if (contained) break;
            }
            if (!contained) throw Denied();
            foreach (var exclusion in owner.exclusions)
            {
                var excluded = (exclusion, candidate) switch
                {
                    (McpPinnedPath excludedFile, McpPinnedPath resultFile) => excludedFile.SameFile(resultFile),
                    (McpPinnedPath.DirectoryLease directory, McpPinnedPath resultFile) => directory.Contains(resultFile, true),
                    (McpPinnedPath.DirectoryLease directory, McpPinnedPath.DirectoryLease resultDirectory) => directory.Contains(resultDirectory, true),
                    _ => false
                };
                if (excluded) throw Denied();
            }
        }
        internal void VerifySmallSourceHash(string? expectedHash, long expectedSize)
        {
            Verify();
            if (candidate is not McpPinnedPath file) throw Denied();
            file.VerifySmallSourceHash(expectedHash, expectedSize);
            Verify();
        }
        internal McpPinnedPath OpenVerifiedFileCopy()
        {
            Verify();
            if (candidate is not McpPinnedPath file) throw Denied();
            var copy = file.OpenVerifiedCopy();
            try { Verify(); return copy; }
            catch (Exception error) { McpAcquisitionCleanup.DisposeAll([copy], error); throw; }
        }
        public void Dispose() { if (disposed) return; disposed = true; candidate.Dispose(); }
    }

    internal void Verify()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        foreach (var lease in leases)
        {
            if (lease is McpPinnedPath file) file.Verify();
            else if (lease is McpPinnedPath.DirectoryLease directory) directory.Verify();
            else throw Denied();
        }
        foreach (var exclusion in exclusions)
        {
            if (exclusion is McpPinnedPath file) file.Verify();
            else if (exclusion is McpPinnedPath.DirectoryLease directory) directory.Verify();
            else throw Denied();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        McpAcquisitionCleanup.DisposeAll(exclusions.AsEnumerable().Reverse().Concat(exclusionAnchors.AsEnumerable().Reverse()).Concat(leases.AsEnumerable().Reverse()));
    }

    // Root containment does not authorize an imported word list or hash reference.
    // Until those sources have their own scope proof, refuse such historical jobs.
    private static void RejectUnverifiedSources(ScanRequest request)
    {
        if (request.SelectedRules is null || request.SelectedRules.Length > 1000) throw Denied();
        var nodes = 0;
        VisitContent(request.Content, 1);
        VisitName(request.NameCondition, 1);
        foreach (var rule in request.SelectedRules)
        {
            if (rule is null) throw Denied();
            VisitContent(rule.Condition, 1); VisitName(rule.NameCondition, 1);
        }

        void Limit(int depth) { if (depth > 64 || ++nodes > 16384) throw Denied(); }
        void VisitContent(RuleCondition? condition, int depth)
        {
            if (condition is null) return;
            Limit(depth);
            if (!Enum.IsDefined(condition.Type) || condition.Type == ConditionType.WordList ||
                condition.WordList is not null || condition.WordListSource is not null || condition.Children is null ||
                condition.Type == ConditionType.FileHash && condition.FileHash is null ||
                condition.FileHash is { } hash && (!Enum.IsDefined(hash.Source) || hash.Source != FileHashSourceKind.Values ||
                    hash.Reference is not null || hash.Snapshot is not null)) throw Denied();
            foreach (var child in condition.Children) { if (child is null) throw Denied(); VisitContent(child, depth + 1); }
        }
        void VisitName(NameCondition? condition, int depth)
        {
            if (condition is null) return;
            Limit(depth);
            if (!Enum.IsDefined(condition.Type) || condition.Type == NameConditionType.WordList ||
                condition.WordList is not null || condition.WordListSource is not null || condition.Children is null) throw Denied();
            foreach (var child in condition.Children) { if (child is null) throw Denied(); VisitName(child, depth + 1); }
        }
    }
    private static void DisposeAll(List<IDisposable> leases)
    { for (var i = leases.Count - 1; i >= 0; i--) leases[i].Dispose(); }
    private static IOException Denied() => new("无法确认历史任务的位置范围。");
}
