namespace Search.Infrastructure.Discovery;

/// <summary>One explicitly chosen ordinary directory anchor. No ambient/default authorization.</summary>
internal sealed class ReparseTargetScope : IDisposable
{
    private readonly ReparseSourceLease anchor;
    private ReparseTargetScope(ReparseSourceLease anchor) => this.anchor = anchor;

    internal static ReparseTargetScope Pin(string authorizedDirectory, CancellationToken token) =>
        new(ReparseSourceLease.AcquireDirectory(authorizedDirectory, token));

    internal AuthorizedDirectory AcquireDirectory(ReparseSourceLease source, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        anchor.Verify(); source.Verify();
        if (!source.ContainsDirectoryIdentity(anchor.Identity)) throw Denied();
        var target = ResolveWithin(anchor.Source, source.Source, source.Target);
        // Spelling rejection happens before opening any target metadata. Physical ancestry is
        // checked afterwards; spelling by itself can never establish authorization.
        var acquired = ReparseSourceLease.AcquireDirectory(target, token);
        try
        {
            anchor.Verify(); source.Verify();
            if (!source.ContainsDirectoryIdentity(anchor.Identity) || !acquired.ContainsDirectoryIdentity(anchor.Identity))
                throw Denied();
            token.ThrowIfCancellationRequested();
            return new(anchor, source, acquired);
        }
        catch { acquired.Dispose(); throw; }
    }

    internal static string ResolveWithin(string scope, string source, ReparseTargetDescriptor target)
    {
        var scopeDepth = ReparseSourceSpelling.Components(scope, allowRoot: true).Length;
        var sourceParts = ReparseSourceSpelling.Components(source);
        if (!Within(source, scope) || source == scope) throw Denied();
        string path;
        if (target.Relative)
        {
            var parts = sourceParts[..^1].ToList();
            foreach (var part in target.Target.Split('\\'))
            {
                if (part == ".") continue;
                if (part == "..")
                {
                    if (parts.Count <= scopeDepth) throw Denied();
                    parts.RemoveAt(parts.Count - 1);
                }
                else parts.Add(part);
            }
            path = source[..3] + string.Join("\\", parts);
        }
        else path = target.Target;
        _ = ReparseSourceSpelling.Components(path, allowRoot: true);
        // Conservative exact spelling avoids broadening case-sensitive directories. Aliases,
        // cross-drive spellings and alternate-case roots require separately confirmed scopes.
        if (!Within(path, scope)) throw Denied();
        return path;
    }

    private static bool Within(string path, string scope) => path == scope || ReparseSourceSpelling.IsDescendant(scope, path);
    private static IOException Denied() => new("链接来源或目标不在本次固定的目录范围内，未继续读取。");
    public void Dispose() => anchor.Dispose();

    internal sealed class AuthorizedDirectory : IDisposable
    {
        private readonly ReparseSourceLease anchor, source, directory;
        internal ReparseFileIdentity Identity => directory.Identity;
        internal ReparseSourceLease OpenDescendantDirectory(string relative, CancellationToken token)
        {
            Verify();
            var path = relative.Length == 0 ? directory.Source : DescendantPath(directory.Source, relative);
            var child = ReparseSourceLease.AcquireDirectory(path, token);
            try
            {
                Verify();
                if (!child.ContainsDirectoryIdentity(anchor.Identity) || !child.ContainsDirectoryIdentity(directory.Identity)) throw Denied();
                token.ThrowIfCancellationRequested();
                return child;
            }
            catch { child.Dispose(); throw; }
        }
        internal AuthorizedDirectory(ReparseSourceLease anchor, ReparseSourceLease source, ReparseSourceLease directory)
        { this.anchor = anchor; this.source = source; this.directory = directory; }

        internal void Verify()
        {
            anchor.Verify(); source.Verify(); directory.Verify();
            if (!source.ContainsDirectoryIdentity(anchor.Identity) || !directory.ContainsDirectoryIdentity(anchor.Identity)) throw Denied();
        }

        internal ReparseAuthorizedFile OpenFile(string relativePath, ReparseReadBudget budget, CancellationToken token, ReparseFileOrigin? expected = null)
        {
            ArgumentNullException.ThrowIfNull(budget);
            Verify();
            var path = DescendantPath(directory.Source, relativePath);
            var file = ReparseSourceLease.AcquireFile(path, token);
            try
            {
                Verify();
                if (!file.ContainsDirectoryIdentity(anchor.Identity) || !file.ContainsDirectoryIdentity(directory.Identity)) throw Denied();
                var origin = new ReparseFileOrigin(anchor.Identity, source.Identity, directory.Identity, file.Identity,
                    file.FileLength ?? throw Denied(), relativePath);
                if (expected is not null && expected != origin) throw Denied();
                token.ThrowIfCancellationRequested();
                return new(file, Verify, origin, budget);
            }
            catch { file.Dispose(); throw; }
        }

        internal ReparseAuthorizedFile ReopenVerified(ReparseFileEvidence expected, ReparseReadBudget budget, CancellationToken token)
        {
            ReparseEvidenceCodec.Validate(expected);
            var file = OpenFile(expected.Origin.RelativePath, budget, token, expected.Origin);
            try
            {
                var actual = file.CaptureEvidence(token);
                if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(expected.Sha256), Convert.FromHexString(actual.Sha256))) throw Denied();
                return file;
            }
            catch { file.Dispose(); throw; }
        }

        internal static string DescendantPath(string directory, string relativePath)
        {
            _ = ReparseSourceSpelling.Components(directory, allowRoot: true);
            ArgumentException.ThrowIfNullOrEmpty(relativePath);
            if (relativePath[0] == '\\') throw Denied();
            var full = directory + (directory.EndsWith('\\') ? "" : "\\") + relativePath;
            _ = ReparseSourceSpelling.Components(full); // Rejects .., rooted/drive paths, ADS, ambiguous components.
            return full;
        }
        // Borrowed anchor and source must remain alive; disposal revokes later verification.
        public void Dispose() => directory.Dispose();
    }
}
