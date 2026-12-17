using System.Text;

namespace Search.Infrastructure.Reading;

// Exposes only bytes before the first high bit; the rest is drained for source verification.
internal sealed class AsciiPrefixReader(Stream source) : TextReader
{
    private readonly byte[] buffer = new byte[8192];
    private int position, length;
    private int peeked = -2;
    private bool done;

    public override int Peek()
    {
        if (peeked == -2)
        {
            var one = new char[1];
            peeked = ReadCoreAsync(one, CancellationToken.None, synchronous: true).GetAwaiter().GetResult() == 0 ? -1 : one[0];
        }
        return peeked;
    }

    public override int Read()
    {
        var one = new char[1];
        return ReadInternalAsync(one, CancellationToken.None, synchronous: true).GetAwaiter().GetResult() == 0 ? -1 : one[0];
    }

    public override int Read(char[] output, int index, int count) =>
        ReadInternalAsync(output.AsMemory(index, count), CancellationToken.None, synchronous: true).GetAwaiter().GetResult();

    public override Task<int> ReadAsync(char[] output, int index, int count) => ReadAsync(output.AsMemory(index, count)).AsTask();
    public override ValueTask<int> ReadAsync(Memory<char> output, CancellationToken token = default) => ReadInternalAsync(output, token, synchronous: false);

    private async ValueTask<int> ReadInternalAsync(Memory<char> output, CancellationToken token, bool synchronous)
    {
        token.ThrowIfCancellationRequested();
        if (output.IsEmpty) return 0;
        if (peeked != -2)
        {
            var value = peeked; peeked = -2;
            if (value < 0) return 0;
            output.Span[0] = (char)value;
            return 1;
        }
        return await ReadCoreAsync(output, token, synchronous).ConfigureAwait(false);
    }

    private async ValueTask<int> ReadCoreAsync(Memory<char> output, CancellationToken token, bool synchronous)
    {
        while (!done)
        {
            token.ThrowIfCancellationRequested();
            if (position == length)
            {
                position = 0;
                length = synchronous ? source.Read(buffer.AsSpan()) : await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (length == 0) { done = true; return 0; }
            }
            var available = Math.Min(length - position, output.Length);
            var firstHigh = buffer.AsSpan(position, available).IndexOfAnyInRange((byte)128, byte.MaxValue);
            var count = firstHigh < 0 ? available : firstHigh;
            if (count > 0)
            {
                Encoding.ASCII.GetChars(buffer.AsSpan(position, count), output.Span);
                position += count;
                return count;
            }
            // Bytes in this buffer have already been hashed by the source stream.
            position = length;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = synchronous ? source.Read(buffer.AsSpan()) : await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (read == 0) { done = true; return 0; }
            }
        }
        return 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Array.Clear(buffer);
        base.Dispose(disposing);
    }
}
