namespace Search.Infrastructure.Discovery;

/// <summary>Owns the complete independent source chain. Not wired to production or a worker launcher.</summary>
internal sealed class ReparseReadLease : IDisposable
{
    private readonly ReparseTargetScope scope;
    private readonly ReparseSourceLease link;
    private readonly ReparseTargetScope.AuthorizedDirectory directory;
    private readonly ReparseAuthorizedFile file;
    internal ReparseStoredSource Source { get; }
    internal Search.Application.LinkedContentMetadata CaptureMetadata() => file.CaptureMetadata();

    private ReparseReadLease(ReparseTargetScope scope, ReparseSourceLease link,
        ReparseTargetScope.AuthorizedDirectory directory, ReparseAuthorizedFile file, ReparseStoredSource source)
    { this.scope = scope; this.link = link; this.directory = directory; this.file = file; Source = source; }

    internal static ReparseReadLease Capture(string currentlyAuthorizedScope, string linkPath,
        string relativePath, ReparseReadBudget budget, CancellationToken token) =>
        Acquire(currentlyAuthorizedScope, linkPath, relativePath, budget, token, null);

    internal static ReparseReadLease Reopen(ReparseStoredSource saved, string currentlyAuthorizedScope,
        ReparseReadBudget budget, CancellationToken token)
    {
        // This check is pure and occurs before even looking up a device mapping.
        ReparseStoredSourceCodec.ValidateCurrentScope(saved, currentlyAuthorizedScope);
        return Acquire(currentlyAuthorizedScope, saved.LinkPath, saved.Evidence.Origin.RelativePath, budget, token, saved.Evidence);
    }

    private static ReparseReadLease Acquire(string scopePath, string linkPath, string relativePath,
        ReparseReadBudget budget, CancellationToken token, ReparseFileEvidence? expected)
    {
        ArgumentNullException.ThrowIfNull(budget);
        _ = ReparseSourceSpelling.Components(scopePath, allowRoot: true);
        _ = ReparseSourceSpelling.Components(linkPath);
        if (!ReparseSourceSpelling.IsDescendant(scopePath, linkPath)) throw new IOException("链接来源不在当前明确范围。");
        _ = ReparseTargetScope.AuthorizedDirectory.DescendantPath(scopePath, relativePath);
        token.ThrowIfCancellationRequested();
        ReparseTargetScope? scope = null;
        ReparseSourceLease? link = null;
        ReparseTargetScope.AuthorizedDirectory? directory = null;
        ReparseAuthorizedFile? file = null;
        try
        {
            scope = ReparseTargetScope.Pin(scopePath, token);
            link = ReparseSourceLease.Acquire(linkPath, token);
            directory = scope.AcquireDirectory(link, token);
            file = expected is null ? directory.OpenFile(relativePath, budget, token) : directory.ReopenVerified(expected, budget, token);
            var evidence = expected ?? file.CaptureEvidence(token);
            var source = new ReparseStoredSource(scopePath, linkPath, evidence);
            // Ensure the source can be saved before publishing the acquired chain.
            _ = ReparseStoredSourceCodec.Encode(source);
            token.ThrowIfCancellationRequested();
            return new(scope, link, directory, file, source);
        }
        catch (Exception failure)
        {
            try { DisposeAll(file, directory, link, scope); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
    }

    internal byte[] Read(long offset, int count, CancellationToken token) => file.Read(offset, count, token);

    public void Dispose()
    {
        DisposeAll(file, directory, link, scope);
    }

    private static void DisposeAll(params IDisposable?[] resources)
    {
        List<Exception>? failures = null;
        foreach (var resource in resources)
            try { resource?.Dispose(); }
            catch (Exception error) { (failures ??= []).Add(error); }
        if (failures is not null) throw new AggregateException("链接读取来源释放未全部确认。", failures);
    }
}
