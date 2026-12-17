using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;

namespace Search.CoreHost;

// The only reader of the borrowed duplex pipe during a bounded upload.
internal sealed class BodyIndexUploadReadStream(Stream pipe, BodyIndexSnapshotUpload begin,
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

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this); token.ThrowIfCancellationRequested();
        if (buffer.IsEmpty || Receipt is not null) return 0;
        if (!started)
        {
            _ = BodyIndexSnapshotProtocol.Copy(begin);
            await ready(token).ConfigureAwait(false); started = true;
        }
        if (position == pending.Length)
        {
            CryptographicOperations.ZeroMemory(pending); pending = [];
            var raw = await Frames.ReadAsync<JsonElement>(pipe, token).ConfigureAwait(false);
            var frame = BodyIndexSnapshotProtocol.Read<BodyIndexSnapshotFrame>(raw);
            BodyIndexSnapshotProtocol.ValidateFrame(frame, begin, received);
            if (frame.Receipt is { } receipt)
            {
                var actual = Convert.ToHexString(hash.GetHashAndReset());
                if (actual != receipt.Sha256) throw new InvalidDataException("索引快照上传摘要不一致。");
                Receipt = receipt; progress(); return 0;
            }
            pending = frame.Data!; position = 0; received += pending.Length;
            hash.AppendData(pending); progress();
        }
        var count = Math.Min(buffer.Length, pending.Length - position);
        pending.AsMemory(position, count).CopyTo(buffer); position += count; return count;
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        { disposed = true; CryptographicOperations.ZeroMemory(pending); pending = []; hash.Dispose(); }
        base.Dispose(disposing);
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

