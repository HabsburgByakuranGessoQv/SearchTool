using System.Buffers;
using System.Text;

namespace Search.Infrastructure.Reading;

// ASCII bytes are common to both encodings, so emit them without
// deciding. Bytes already read from the hashing stream are replayed to the final
// decoder through PrefixStream; they must not pass through hashing twice.
internal sealed class AsciiPendingReader(Stream source) : TextReader
{
    private readonly byte[] bytes = new byte[8192];
    private int position, length;
    private bool eof;
    private StreamReader? selected;
    private int peeked = -2;
    internal string? ChosenEncoding { get; private set; }

    public override int Peek()
    {
        if (peeked == -2)
        {
            var one = new char[1];
            peeked = ReadCoreAsync(one, CancellationToken.None, synchronous: true).GetAwaiter().GetResult() == 0 ? -1 : one[0];
        }
        return peeked;
    }

    public override ValueTask<int> ReadAsync(Memory<char> output, CancellationToken cancellationToken = default) =>
        ReadInternalAsync(output, cancellationToken, synchronous: false);

    private async ValueTask<int> ReadInternalAsync(Memory<char> output, CancellationToken cancellationToken, bool synchronous)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (output.IsEmpty) return 0;
        if (peeked != -2)
        {
            var value = peeked; peeked = -2;
            if (value < 0) return 0;
            output.Span[0] = (char)value;
            return 1;
        }
        return await ReadCoreAsync(output, cancellationToken, synchronous).ConfigureAwait(false);
    }

    private async ValueTask<int> ReadCoreAsync(Memory<char> output, CancellationToken token, bool synchronous)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (selected is not null)
                return synchronous ? selected.Read(output.Span) : await selected.ReadAsync(output, token).ConfigureAwait(false);
            if (position == length && !eof)
            {
                position = 0;
                length = synchronous ? source.Read(bytes.AsSpan()) : await source.ReadAsync(bytes, token).ConfigureAwait(false);
                eof = length == 0;
            }
            var available = Math.Min(length - position, output.Length);
            var firstHigh = bytes.AsSpan(position, available).IndexOfAnyInRange((byte)128, byte.MaxValue);
            var written = firstHigh < 0 ? available : firstHigh;
            if (written != 0)
            {
                Encoding.ASCII.GetChars(bytes.AsSpan(position, written), output.Span);
                position += written;
            }
            if (written != 0) return written;
            if (position == length && eof) return 0;

            // At the first non-ASCII byte, collect a bounded sample regardless of
            // how many bytes each source read returns. The prefix has already gone
            // through the source stream and will be replayed without hashing again.
            if (position != 0)
            {
                var remaining = length - position;
                bytes.AsSpan(position, remaining).CopyTo(bytes);
                position = 0; length = remaining;
            }
            while (!eof && length < bytes.Length)
            {
                token.ThrowIfCancellationRequested();
                var read = synchronous ? source.Read(bytes.AsSpan(length)) : await source.ReadAsync(bytes.AsMemory(length), token).ConfigureAwait(false);
                length += read; eof = read == 0;
            }
            // Include the already-read lookahead in the decision and replay it once.
            var prefixLength = length - position;
            var prefix = new byte[prefixLength + 4];
            bytes.AsSpan(position, prefixLength).CopyTo(prefix);
            if (!eof && length == bytes.Length)
            {
                token.ThrowIfCancellationRequested();
                var read = synchronous ? source.Read(prefix.AsSpan(prefixLength, 1)) : await source.ReadAsync(prefix.AsMemory(prefixLength, 1), token).ConfigureAwait(false);
                eof = read == 0;
                prefixLength += read;
            }
            var strictUtf8 = new UTF8Encoding(false, true);
            var strictGb = Encoding.GetEncoding("GB18030", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            // An incomplete UTF-8 scalar needs at most three more bytes to decide.
            while (!eof && prefixLength < prefix.Length &&
                IsValid(strictUtf8, prefix.AsSpan(0, prefixLength), false) &&
                !IsValid(strictUtf8, prefix.AsSpan(0, prefixLength), true))
            {
                token.ThrowIfCancellationRequested();
                var read = synchronous ? source.Read(prefix.AsSpan(prefixLength, 1)) : await source.ReadAsync(prefix.AsMemory(prefixLength, 1), token).ConfigureAwait(false);
                eof = read == 0;
                prefixLength += read;
            }
            var status = Rune.DecodeFromUtf8(prefix.AsSpan(0, prefixLength), out _, out _);
            var useGb = status == OperationStatus.InvalidData ||
                !IsValid(strictUtf8, prefix.AsSpan(0, prefixLength), eof) &&
                IsValid(strictGb, prefix.AsSpan(0, prefixLength), eof);
            var encoding = useGb ? strictGb : strictUtf8;
            ChosenEncoding = encoding.WebName;
            selected = new StreamReader(new PrefixStream(prefix, prefixLength, source), encoding,
                detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: false);
        }
    }

    private static bool IsValid(Encoding encoding, ReadOnlySpan<byte> input, bool final)
    {
        try { encoding.GetDecoder().GetCharCount(input, flush: final); return true; }
        catch (DecoderFallbackException) { return false; }
    }

    public override int Read(char[] buffer, int index, int count) =>
        ReadInternalAsync(buffer.AsMemory(index, count), CancellationToken.None, synchronous: true).GetAwaiter().GetResult();
    public override Task<int> ReadAsync(char[] buffer, int index, int count) => ReadAsync(buffer.AsMemory(index, count)).AsTask();
    protected override void Dispose(bool disposing) { if (disposing) selected?.Dispose(); base.Dispose(disposing); }

    private sealed class PrefixStream(byte[] prefix, int prefixLength, Stream remainder) : Stream
    {
        private int position;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (position == prefixLength) return remainder.Read(buffer);
            var count = Math.Min(buffer.Length, prefixLength - position);
            prefix.AsSpan(position, count).CopyTo(buffer); position += count; return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (position == prefixLength) return remainder.ReadAsync(buffer, cancellationToken);
            var count = Math.Min(buffer.Length, prefixLength - position);
            prefix.AsSpan(position, count).CopyTo(buffer.Span); position += count;
            return ValueTask.FromResult(count);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
