using Search.Contracts;
using SharedLeaseDraft;

namespace Search.Infrastructure.Discovery;

/// <summary>
/// Current task authority, never serialized or reconstructed from results. A trusted caller must
/// supply explicitly approved roots. This internal adapter does not enable link discovery.
/// </summary>
internal sealed class ReparseTaskScope
{
    private readonly HashSet<string> roots;
    private readonly object gate = new();
    private readonly CancellationToken lifetime;
    private readonly long maximumTaskBytes;
    private readonly int maximumTaskReads, maximumTaskSessions;
    private long remainingBytes;
    private int remainingReads;
    private int remainingSessions;
    internal CancellationToken Lifetime => lifetime;

    internal ReparseTaskScope(IEnumerable<string> approvedRoots, long maximumBytes, int maximumReads,
        int maximumSessions, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(approvedRoots);
        if (maximumBytes is < 0 or > 16L * 1024 * 1024 * 1024 || maximumReads is < 1 or > 1048576 ||
            maximumSessions is < 1 or > 32768) throw new ArgumentOutOfRangeException();
        roots = new(StringComparer.Ordinal);
        foreach (var root in approvedRoots)
        {
            _ = ReparseSourceSpelling.Components(root, allowRoot: true);
            if (!roots.Add(root) || roots.Count > 128)
                throw new ArgumentException("链接授权范围重复或超过上限。", nameof(approvedRoots));
        }
        if (roots.Count == 0) throw new ArgumentException("链接读取需要当前明确授权范围。", nameof(approvedRoots));
        this.lifetime = lifetime;
        maximumTaskBytes = maximumBytes; maximumTaskReads = maximumReads; maximumTaskSessions = maximumSessions;
        remainingBytes = maximumBytes; remainingReads = maximumReads; remainingSessions = maximumSessions;
    }

    internal void ValidateIntent(LinkedScanSelection selection)
    {
        var frozen = LinkedScanSelectionContract.Copy(selection);
        lifetime.ThrowIfCancellationRequested();
        if (frozen.ScopeRoots.Any(root => !roots.Contains(root)) || maximumTaskBytes > frozen.MaximumReadBytes ||
            maximumTaskReads > frozen.MaximumReadCalls || maximumTaskSessions > frozen.MaximumSessions)
            throw new UnauthorizedAccessException("当前授权范围或任务预算与冻结请求不一致。");
    }

    internal void ValidateCurrent(string scope, string link, string relative, LinkedFileSource? saved)
    {
        lifetime.ThrowIfCancellationRequested();
        if (!roots.Contains(scope)) throw new UnauthorizedAccessException("保存的链接来源不授予当前任务访问权限。");
        _ = ReparseTargetScope.AuthorizedDirectory.DescendantPath(link, relative);
        if (!ReparseSourceSpelling.IsDescendant(scope, link))
            throw new UnauthorizedAccessException("链接不在当前明确授权范围内。");
        if (saved is not null)
        {
            LinkedFileSourceContract.Validate(saved);
            if (saved.ScopePath != scope || saved.LinkPath != link || saved.RelativePath != relative)
                throw new InvalidDataException("链接重开来源与当前选择不一致。");
        }
    }

    internal void Reserve(long bytes, int reads)
    {
        if (bytes is < 0 or > 16L * 1024 * 1024 * 1024 || reads is < 1 or > 1048576)
            throw new ArgumentOutOfRangeException();
        lock (gate)
        {
            lifetime.ThrowIfCancellationRequested();
            if (remainingSessions == 0 || bytes > remainingBytes || reads > remainingReads)
                throw new IOException("链接任务总读取预算已用尽；不能重置后继续或记为无命中。");
            remainingSessions--; remainingBytes -= bytes; remainingReads -= reads;
        }
    }

    internal void ReserveDirectorySession()
    {
        lock (gate)
        {
            lifetime.ThrowIfCancellationRequested();
            if (remainingSessions == 0) throw new IOException("链接任务总读取预算已用尽；不能重置后继续或记为无命中。");
            remainingSessions--;
        }
    }

    internal void ChargeDirectoryPage()
    {
        lock (gate)
        {
            lifetime.ThrowIfCancellationRequested();
            if (remainingReads == 0) throw new IOException("链接任务总读取预算已用尽；不能重置后继续或记为无命中。");
            remainingReads--;
        }
    }

    internal Task<ReparseCompletedDirectory> ReadDirectoryAsync(SharedReaderLease trustedAssets,
        string scope, string directory, TimeSpan timeout, Action<ReparseDirectoryIdentity>? validateOpened = null)
    {
        ArgumentNullException.ThrowIfNull(trustedAssets);
        lifetime.ThrowIfCancellationRequested();
        if (!roots.Contains(scope)) throw new UnauthorizedAccessException("目录发现需要当前明确批准范围。");
        _ = ReparseSourceSpelling.Components(directory, allowRoot: true);
        if (directory != scope && !ReparseSourceSpelling.IsDescendant(scope, directory))
            throw new UnauthorizedAccessException("目录发现不能越出本次固定范围。");
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2)) throw new ArgumentOutOfRangeException(nameof(timeout));
        ReserveDirectorySession();
        return ReparseDirectoryClient.ReadAsync(trustedAssets, scope, directory, timeout, lifetime, ChargeDirectoryPage, validateOpened: validateOpened);
    }

    internal Task<ReparseCompletedDirectory> ReadLinkedDirectoryAsync(SharedReaderLease trustedAssets,
        string scope, string link, string relative, TimeSpan timeout, Action<ReparseDirectoryIdentity>? validateOpened = null)
    {
        ArgumentNullException.ThrowIfNull(trustedAssets);
        lifetime.ThrowIfCancellationRequested();
        if (!roots.Contains(scope)) throw new UnauthorizedAccessException("链接目录发现需要当前明确批准范围。");
        _ = ReparseSourceSpelling.Components(link);
        if (!ReparseSourceSpelling.IsDescendant(scope, link)) throw new UnauthorizedAccessException();
        var alias = relative.Length == 0 ? link : ReparseTargetScope.AuthorizedDirectory.DescendantPath(link, relative);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2)) throw new ArgumentOutOfRangeException(nameof(timeout));
        ReserveDirectorySession();
        return ReparseDirectoryClient.ReadAsync(trustedAssets, scope, alias, timeout, lifetime, ChargeDirectoryPage, link, relative, validateOpened);
    }

    internal Task<ReparseWorkerClient> OpenAsync(SharedReaderLease trustedAssets, string scope, string link,
        string relative, long maximumBytes, int maximumReads, TimeSpan timeout, LinkedFileSource? saved = null)
        => OpenCoreAsync(trustedAssets, scope, link, relative, maximumBytes, maximumReads, timeout, saved, lifetime);

    private Task<ReparseWorkerClient> OpenCoreAsync(SharedReaderLease trustedAssets, string scope, string link,
        string relative, long maximumBytes, int maximumReads, TimeSpan timeout, LinkedFileSource? saved, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(trustedAssets);
        token.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2)) throw new ArgumentOutOfRangeException(nameof(timeout));
        ValidateCurrent(scope, link, relative, saved);
        var expected = saved is null ? null : ReparsePublicSource.ToExpected(saved);
        // Reserve the entire worker allowance before launch. Hashing, failed reads and uncertain
        // exits cannot refund it. Thus concurrent children cannot each reset the task-wide ceiling.
        Reserve(maximumBytes, maximumReads);
        return ReparseWorkerClient.OpenAsync(trustedAssets, scope, link, relative, maximumBytes, maximumReads,
            expected, timeout, token);
    }

    internal async Task<ReparseCompletedRead> ReadCompletedAsync(SharedReaderLease trustedAssets, string scope,
        string link, string relative, long maximumBytes, int maximumReads, int maximumBufferedBytes,
        TimeSpan timeout, LinkedFileSource? saved = null, CancellationToken token = default)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        if (maximumBufferedBytes is < 0 or > ReparseCompletedRead.MaximumBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBufferedBytes));
        var client = await OpenCoreAsync(trustedAssets, scope, link, relative, maximumBytes,
            maximumReads, timeout, saved, cancellation.Token).ConfigureAwait(false);
        // ReadCompletedAsync owns both successful completion and exceptional cleanup; do not
        // add a second throwing disposal after transferring ownership of the returned bytes.
        return await client.ReadCompletedAsync(maximumBufferedBytes, cancellation.Token).ConfigureAwait(false);
    }

    internal async Task<Search.Application.ContentReadSession> OpenTextAsync(SharedReaderLease trustedAssets,
        string scope, string link, string relative, long maximumBytes, int maximumReads,
        int maximumBufferedBytes, TimeSpan timeout, Search.Application.TextReadOptions options, LinkedFileSource? saved = null,
        CancellationToken token = default)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        Search.Infrastructure.Reading.LinkedTextSession.ValidateOptions(options);
        var completed = await ReadCompletedAsync(trustedAssets, scope, link, relative, maximumBytes,
            maximumReads, maximumBufferedBytes, timeout, saved, cancellation.Token).ConfigureAwait(false);
        return Search.Infrastructure.Reading.LinkedTextSession.Take(completed, options, cancellation.Token);
    }

    internal async Task<Search.Application.ContentReadSession> OpenCandidateTextAsync(SharedReaderLease trustedAssets,
        ReparseLinkedCandidate candidate, long maximumBytes, int maximumReads, int maximumBufferedBytes,
        TimeSpan timeout, Search.Application.TextReadOptions options)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        Search.Infrastructure.Reading.LinkedTextSession.ValidateOptions(options);
        var completed = await ReadCompletedAsync(trustedAssets, candidate.Scope, candidate.Link, candidate.Relative,
            maximumBytes, maximumReads, maximumBufferedBytes, timeout).ConfigureAwait(false);
        try
        {
            candidate.ValidateRead(completed.Source);
            return Search.Infrastructure.Reading.LinkedTextSession.Take(completed, options, lifetime);
        }
        catch { completed.Dispose(); throw; }
    }
}
