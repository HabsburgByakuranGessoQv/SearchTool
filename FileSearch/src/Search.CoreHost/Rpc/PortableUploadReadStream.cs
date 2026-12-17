using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;

namespace Search.CoreHost;

// Borrows the duplex pipe. It is its only reader until the upload receipt is
// consumed; disposing this adapter never closes the accepted connection.
internal sealed class PortableUploadReadStream(Stream pipe, PortableUploadBegin begin,
    Func<CancellationToken, Task> ready, Action progress) : Stream
{
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private byte[] pending = [];
    private int position;
    private long received;
    private bool started, disposed;
    internal ArchiveTransferReceipt? Receipt { get; private set; }
    public override bool CanRead => !disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty || Receipt is not null) return 0;
        if (!started)
        {
            PortableWorkspaceProtocol.Validate(begin);
            await ready(cancellationToken).ConfigureAwait(false);
            started = true;
        }
        if (position == pending.Length)
        {
            var raw = await Frames.ReadAsync<JsonElement>(pipe, cancellationToken).ConfigureAwait(false);
            var frame = PortableWorkspaceProtocol.Read<PortableUploadFrame>(raw);
            PortableWorkspaceProtocol.ValidateFrame(frame, begin.OperationId, received, begin.Length);
            if (frame.Receipt is { } receipt)
            {
                var actual = Convert.ToHexString(hash.GetHashAndReset());
                if (!string.Equals(actual, receipt.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("会话上传内容校验失败。");
                Receipt = receipt with { Sha256 = actual };
                progress();
                return 0;
            }
            pending = frame.Data!;
            position = 0;
            received += pending.Length;
            hash.AppendData(pending);
            progress();
        }
        var count = Math.Min(buffer.Length, pending.Length - position);
        pending.AsMemory(position, count).CopyTo(buffer);
        position += count;
        return count;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed) { disposed = true; hash.Dispose(); pending = []; }
        base.Dispose(disposing);
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
