using System.Text.Json;
using Search.Contracts;

namespace Search.CoreHost;

// Writes only framed chunks. The final receipt is sent by the session after source validation.
internal sealed class ArchiveTransferStream(string requestId, Func<RpcResponse, CancellationToken, Task> send,
    long maximumBytes = ArchiveTransferContract.MaximumBytes) : Stream
{
    private long offset;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => offset;
    public override long Position { get => offset; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (!buffer.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(buffer.Length, ArchiveTransferContract.ChunkSize);
            if (count > maximumBytes - offset) throw new InvalidDataException("文件超过本次交接限额。");
            var frame = new ArchiveTransferFrame(offset, buffer[..count].ToArray());
            await send(new RpcResponse(requestId, true, JsonSerializer.SerializeToElement(frame, Protocol.Json)),
                cancellationToken).ConfigureAwait(false);
            offset += count;
            buffer = buffer[count..];
        }
    }
}
