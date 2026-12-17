namespace Search.Infrastructure.Discovery;

/// <summary>Owns the complete current-authorized link chain while its target directory is enumerated.</summary>
internal sealed class ReparseLinkedDirectoryLease : IDisposable
{
    private readonly ReparseTargetScope scope;
    private readonly ReparseSourceLease link, directory;
    private readonly ReparseTargetScope.AuthorizedDirectory target;
    private bool disposed;
    internal ReparseFileIdentity Identity => directory.Identity;
    internal ReparseFileIdentity LinkIdentity => link.Identity;
    internal ReparseFileIdentity TargetIdentity => target.Identity;
    private ReparseLinkedDirectoryLease(ReparseTargetScope scope, ReparseSourceLease link,
        ReparseTargetScope.AuthorizedDirectory target, ReparseSourceLease directory)
    { this.scope = scope; this.link = link; this.target = target; this.directory = directory; }

    internal static ReparseLinkedDirectoryLease Open(string currentScope, string linkPath, string relative)
    {
        _ = ReparseSourceSpelling.Components(currentScope, allowRoot: true); _ = ReparseSourceSpelling.Components(linkPath);
        if (!ReparseSourceSpelling.IsDescendant(currentScope, linkPath)) throw new UnauthorizedAccessException();
        if (relative.Length != 0) _ = ReparseTargetScope.AuthorizedDirectory.DescendantPath(linkPath, relative);
        ReparseTargetScope? scope = null; ReparseSourceLease? link = null, directory = null;
        ReparseTargetScope.AuthorizedDirectory? target = null;
        try
        {
            scope = ReparseTargetScope.Pin(currentScope, default);
            link = ReparseSourceLease.Acquire(linkPath, default);
            target = scope.AcquireDirectory(link, default);
            directory = target.OpenDescendantDirectory(relative, default);
            return new(scope, link, target, directory);
        }
        catch (Exception failure)
        {
            try { Release(directory, target, link, scope); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
    }

    internal ReparseDirectoryEntry[]? ReadPage()
    {
        if (disposed) throw new ObjectDisposedException(nameof(ReparseLinkedDirectoryLease));
        target.Verify(); directory.Verify();
        if (!directory.ContainsDirectoryIdentity(target.Identity)) throw new IOException("目标目录身份改变。");
        var page = directory.ReadDirectoryPage(default);
        target.Verify(); directory.Verify();
        return page;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true; Release(directory, target, link, scope);
    }

    private static void Release(params IDisposable?[] resources)
    {
        List<Exception>? failures = null;
        foreach (var resource in resources)
            try { resource?.Dispose(); } catch (Exception error) { (failures ??= []).Add(error); }
        if (failures is not null) throw new AggregateException("链接目录租约释放失败。", failures);
    }
}
