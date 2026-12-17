using Search.Application;
using Search.Contracts;
using Search.Engine;

namespace Search.Infrastructure.Discovery;

/// <summary>Retains current authorization while a preview consumes already verified text.</summary>
internal sealed class ReparseAuthorizedSession : ContentReadSession, ILinkedContentReadSession
{
    private readonly ContentReadSession source;
    private readonly ReparseAuthorizationRegistry.Lease authorization;
    private readonly GuardedReader reader;
    private int disposed;
    internal ReparseAuthorizedSession(ContentReadSession source, ReparseAuthorizationRegistry.Lease authorization)
    {
        this.source = source; this.authorization = authorization;
        reader = new(source.Reader, authorization.Scope.Lifetime);
    }
    public LinkedFileSource LinkedSource => ((ILinkedContentReadSession)source).LinkedSource;
    public LinkedContentMetadata? LinkedMetadata => ((ILinkedContentReadSession)source).LinkedMetadata;
    public override TextReader Reader => reader;
    public override string Provider => source.Provider;
    public override ReadCoverage Coverage => source.Coverage;
    public override string? Reason => source.Reason;
    public override string? SourceHash => source.SourceHash;
    public override TextLineBreaks LineBreaks => source.LineBreaks;
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        reader.Dispose();
        try { await source.DisposeAsync().ConfigureAwait(false); }
        finally { authorization.Dispose(); }
    }

    private sealed class GuardedReader(TextReader source, CancellationToken permission) : TextReader
    {
        private bool disposed;
        private void Check() { ObjectDisposedException.ThrowIf(disposed, this); permission.ThrowIfCancellationRequested(); }
        public override int Peek() { Check(); var result = source.Peek(); Check(); return result; }
        public override int Read() { Check(); var result = source.Read(); Check(); return result; }
        public override int Read(char[] buffer, int index, int count) => Read(buffer.AsSpan(index, count));
        public override int Read(Span<char> buffer)
        {
            Check(); var count = source.Read(buffer);
            try { Check(); return count; } catch { buffer[..count].Clear(); throw; }
        }
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            Check(); using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(permission, cancellationToken);
            var count = await source.ReadAsync(buffer, cancellation.Token).ConfigureAwait(false);
            try { Check(); cancellation.Token.ThrowIfCancellationRequested(); return count; }
            catch { buffer.Span[..count].Clear(); throw; }
        }
        protected override void Dispose(bool disposing) { disposed = true; base.Dispose(disposing); }
    }
}
