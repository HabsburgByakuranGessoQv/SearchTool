namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    private readonly AsyncLocal<ParseCachePublicationScope?> parseCachePublication = new();

    // A document extracted from a container is not publishable until its outer
    // source, consumer and resource cleanup have all succeeded. The immutable
    // content key does not replace those outer checks.
    internal ParseCachePublicationScope BeginParseCachePublication() => new(this);

    private async Task StoreParseCacheAsync(DocumentParseKey? key, ParsedDocument? value, DocumentParseCacheProbe? probe, CancellationToken token)
    {
        if (key is null || value is null || probe is null || Volatile.Read(ref parseCacheUnavailable) != 0) return;
        if (parseCachePublication.Value is not { } scope)
        {
            await StoreParseCacheImmediatelyAsync(key, value, probe, token).ConfigureAwait(false);
            return;
        }
        try { token.ThrowIfCancellationRequested(); scope.Stage(key, value, probe); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            CheckReadFailure(error);
            Interlocked.Exchange(ref parseCacheUnavailable, 1);
        }
    }

    internal sealed class ParseCachePublicationScope : IDisposable
    {
        internal const long MaximumPendingBytes = 16L * 1024 * 1024;
        private readonly LocalContentReader owner;
        private readonly ParseCachePublicationScope? parent;
        private readonly object gate = new();
        private readonly List<Pending> values = [];
        private long bytes;
        private bool closed, disposed;

        internal ParseCachePublicationScope(LocalContentReader owner)
        {
            this.owner = owner;
            parent = owner.parseCachePublication.Value;
            owner.parseCachePublication.Value = this;
        }

        internal void Stage(DocumentParseKey key, ParsedDocument value, DocumentParseCacheProbe probe)
        {
            if (!key.Accepts(value) || probe.Generation <= 0) return;
            var charge = value.AccountedBytes + 512L + 2L * (key.SourceSha256.Length + key.Extension.Length + key.AssetSha256.Length + key.EnvironmentSha256.Length);
            lock (gate)
            {
                if (closed || values.Count >= 32 || charge > MaximumPendingBytes - bytes ||
                    values.Any(entry => entry.Key == key)) return;
                values.Add(new(key, value, probe));
                bytes += charge;
            }
        }

        internal async Task CommitAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Pending[] pending;
            lock (gate)
            {
                if (closed) return;
                if (!ReferenceEquals(owner.parseCachePublication.Value, this))
                    throw new InvalidOperationException("解析缓存发布范围不一致。");
                closed = true;
                pending = values.ToArray(); values.Clear(); bytes = 0;
            }
            foreach (var value in pending)
            {
                if (parent is not null) parent.Stage(value.Key, value.Value, value.Probe);
                else await owner.StoreParseCacheImmediatelyAsync(value.Key, value.Value, value.Probe, token).ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true; closed = true; values.Clear(); bytes = 0;
            }
            if (ReferenceEquals(owner.parseCachePublication.Value, this))
                owner.parseCachePublication.Value = parent;
        }

        private sealed record Pending(DocumentParseKey Key, ParsedDocument Value, DocumentParseCacheProbe Probe);
    }
}

