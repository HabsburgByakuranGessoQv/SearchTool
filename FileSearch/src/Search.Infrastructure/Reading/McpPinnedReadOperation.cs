using System.Security.Cryptography;
using System.Runtime.Versioning;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Reading;

// Caller cancellation stops waiting, not necessarily the underlying disk I/O. Tracked
// ownership and its buffer remain alive until the actual read and cleanup finish.
[SupportedOSPlatform("windows")]
internal static class McpPinnedReadOperation
{
    internal static Task<byte[]> ReadAsync(LocalContentReader owner, McpPinnedPath path, ISourceReadLimiter limiter,
        long offset, int count, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (offset < 0 || count is < 1 or > 65536) { path.Dispose(); throw new ArgumentOutOfRangeException(nameof(count)); }
        return ReadOwnedAsync(owner, path, new PinnedStream(path, offset), limiter, count, token);
    }

    internal static async Task<byte[]> ReadOwnedAsync(LocalContentReader owner, IAsyncDisposable resource, Stream source,
        ISourceReadLimiter limiter, int count, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(owner); ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(limiter);
        if (count is < 1 or > 65536)
        { await resource.DisposeAsync().ConfigureAwait(false); throw new ArgumentOutOfRangeException(nameof(count)); }
        LocalContentReader.TrackedSourceLease tracked;
        try { token.ThrowIfCancellationRequested(); tracked = owner.RegisterTrackedSource(); }
        catch { await resource.DisposeAsync().ConfigureAwait(false); throw; }
        try { tracked.Attach(resource); }
        catch { try { await tracked.DisposeAsync().ConfigureAwait(false); } finally { await resource.DisposeAsync().ConfigureAwait(false); } throw; }
        var operation = ReadAndReleaseAsync(tracked, source, limiter, count, token);
        try
        {
            var bytes = await operation.WaitAsync(token).ConfigureAwait(false);
            if (token.IsCancellationRequested) { CryptographicOperations.ZeroMemory(bytes); token.ThrowIfCancellationRequested(); }
            return bytes;
        }
        catch
        {
            _ = operation.ContinueWith(task =>
            {
                if (task.IsCompletedSuccessfully) CryptographicOperations.ZeroMemory(task.Result);
                else _ = task.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private static async Task<byte[]> ReadAndReleaseAsync(LocalContentReader.TrackedSourceLease tracked, Stream source,
        ISourceReadLimiter limiter, int count, CancellationToken token)
    {
        var buffer = new byte[count];
        byte[]? result = null;
        try
        {
            var length = await limiter.ReadAsync(source, buffer, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (length < 0 || length > count) throw new InvalidDataException("读取结果无法确认。");
            result = buffer.AsSpan(0, length).ToArray();
            await tracked.DisposeAsync().ConfigureAwait(false);
            return result;
        }
        catch
        {
            if (result is not null) CryptographicOperations.ZeroMemory(result);
            await tracked.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private sealed class PinnedStream(McpPinnedPath path, long offset) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (destination.IsEmpty) return 0;
            // Do not let a potentially blocking synchronous call borrow the caller's buffer.
            var bytes = await Task.Run(() => path.Read(offset, destination.Length), CancellationToken.None).ConfigureAwait(false);
            try { token.ThrowIfCancellationRequested(); bytes.CopyTo(destination); return bytes.Length; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
