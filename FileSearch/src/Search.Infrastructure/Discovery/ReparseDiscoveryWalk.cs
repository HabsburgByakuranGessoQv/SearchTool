using Search.Application;
using Search.Contracts;
using SharedLeaseDraft;

namespace Search.Infrastructure.Discovery;

internal sealed record ReparseDiscoveryResult(HashSet<string> OrdinaryPaths, HashSet<string> ExpandedLinks,
    ReparseLinkedCandidate[] LinkedCandidates);

internal sealed class ReparseDiscoveryPathBudget(int maximumCharacters = 8 * 1024 * 1024)
{
    private int used;
    internal void Charge(string path)
    {
        if (maximumCharacters < 1 || path.Length > maximumCharacters - used)
            throw new IOException("发现路径内存预算用尽。");
        used += path.Length;
    }
    internal void Release(string path)
    {
        if (path.Length > used) throw new InvalidOperationException("发现路径预算不一致。");
        used -= path.Length;
    }
}

internal sealed class ReparseDiscoveryCandidates
{
    private readonly HashSet<string> paths = new(StringComparer.Ordinal);
    private readonly List<string> linkedAliases = [];
    private readonly List<ReparseLinkedCandidate> linked = [];
    private readonly HashSet<string> expandedLinks = new(StringComparer.Ordinal);
    private bool completed;

    internal void Add(string alias, ReparseLinkedCandidate? candidate)
    {
        if (completed) throw new InvalidOperationException("发现结果已经完成。");
        if (paths.Count >= 32768 || !paths.Add(alias)) throw new IOException("候选文件重复或超过任务上限，发现未完成。");
        if (candidate is null) return;
        linkedAliases.Add(alias); linked.Add(candidate); expandedLinks.Add(candidate.Link);
    }

    internal ReparseDiscoveryResult Complete(CancellationToken token)
    {
        if (completed) throw new InvalidOperationException("发现结果已经完成。");
        token.ThrowIfCancellationRequested();
        completed = true;
        foreach (var alias in linkedAliases) { token.ThrowIfCancellationRequested(); paths.Remove(alias); }
        token.ThrowIfCancellationRequested();
        return new(paths, expandedLinks, linked.ToArray());
    }
}

/// <summary>Bounded discovery transaction. No partial candidate set is returned as a complete walk.</summary>
internal static class ReparseDiscoveryWalk
{
    private sealed record Node(string Scope, string Alias, string? Link, string Relative, int Depth,
        ReparseFileIdentity? ExpectedDirectory, ReparseFileIdentity? ExpectedLink, ReparseFileIdentity? ExpectedTarget);

    internal static async Task<ReparseDiscoveryResult> DiscoverAsync(LinkedScanPreparation preparation,
        ReparseTaskScope currentAuthority, SharedReaderLease assets, Func<Task>? checkpoint = null)
    {
        ArgumentNullException.ThrowIfNull(preparation); ArgumentNullException.ThrowIfNull(currentAuthority);
        ArgumentNullException.ThrowIfNull(assets);
        var request = preparation.CopyRequest(); var selection = preparation.CopySelection();
        ValidateDefinition(request, selection);
        currentAuthority.ValidateIntent(selection);
        var token = currentAuthority.Lifetime;
        var guard = new ReparseDiscoveryGuard(); var queue = new Queue<Node>();
        var files = new ReparseDiscoveryCandidates();
        var directories = 0; var pathBudget = new ReparseDiscoveryPathBudget();
        foreach (var scope in selection.ScopeRoots) Schedule(new(scope, scope, null, "", 0, null, null, null));
        var timeout = TimeSpan.FromSeconds(selection.WorkerTimeoutSeconds);
        while (queue.TryDequeue(out var node))
        {
            if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            void Admit(ReparseDirectoryIdentity origin) => guard.Admit(origin, node.Depth, token,
                node.ExpectedDirectory, node.ExpectedLink, node.ExpectedTarget);
            var page = node.Link is null
                ? await currentAuthority.ReadDirectoryAsync(assets, node.Scope, node.Alias, timeout, Admit).ConfigureAwait(false)
                : await currentAuthority.ReadLinkedDirectoryAsync(assets, node.Scope, node.Link, node.Relative, timeout, Admit).ConfigureAwait(false);
            for (var entryIndex = 0; entryIndex < page.Entries.Length; entryIndex++)
            {
                token.ThrowIfCancellationRequested();
                var entry = page.Entries[entryIndex];
                var alias = ReparseTargetScope.AuthorizedDirectory.DescendantPath(node.Alias, entry.Name);
                var identity = new ReparseFileIdentity(page.Identity.Volume, entry.FileIdLow, entry.FileIdHigh);
                var isDirectory = entry.Attributes.HasFlag(FileAttributes.Directory);
                var reparse = entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
                if (isDirectory && !request.IncludeSubfolders) continue;
                if (reparse)
                {
                    if (!isDirectory || node.Link is not null || entry.ReparseTag is not (0xA0000003 or 0xA000000C))
                        throw new NotSupportedException("发现未支持的文件链接、嵌套链接或重解析类型；未把剩余范围标记完整。");
                    Schedule(new(node.Scope, alias, alias, "", node.Depth + 1, null, identity, null));
                }
                else if (isDirectory)
                {
                    var relative = node.Link is null ? "" : node.Relative.Length == 0 ? entry.Name : node.Relative + "\\" + entry.Name;
                    Schedule(new(node.Scope, alias, node.Link, relative, node.Depth + 1, identity, page.LinkIdentity, page.TargetIdentity));
                }
                else
                {
                    pathBudget.Charge(alias);
                    var linked = node.Link is null ? null : ReparseLinkedCandidate.Create(page, node.Link, node.Relative, entryIndex);
                    files.Add(alias, linked);
                }
            }
            // Descendants and candidates retain the original link spelling.
            if (node.Link is null || node.Alias != node.Link) pathBudget.Release(node.Alias);
        }
        token.ThrowIfCancellationRequested();
        return files.Complete(token);

        void Schedule(Node node)
        {
            token.ThrowIfCancellationRequested();
            if (node.Depth > 128 || ++directories > 8192) throw new IOException("递归层级或目录调度预算用尽，发现未完成。");
            pathBudget.Charge(node.Alias); queue.Enqueue(node);
        }
    }

    internal static void ValidateDefinition(ScanRequest request, LinkedScanSelection selection)
    {
        LinkedScanSelectionContract.ValidateRequest(request, selection);
        // Physical-target exclusions need their own interpretation and proof, not alias-only filtering.
        if (request.ExcludedRoots is not { Length: 0 } || request.FolderFilter is not null)
            throw new NotSupportedException("链接发现的物理目标排除/目录过滤尚未接合，不能忽略条件后展开。");
    }
}
