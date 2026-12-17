namespace Search.Infrastructure.Reading;

// The underlying Latin-1 reader maps each byte to one character. Strip the formatting bit
// after the original bytes have been hashed so offsets and source identity stay stable.
internal sealed class LegacySevenBitReader(TextReader source) : TextReader
{
    internal const int Mask = 0x7f;
    internal const string ObservationEncoding = "x-filesearch-legacy-7bit";

    public override int Peek() => Decode(source.Peek());
    public override int Read() => Decode(source.Read());

    public override int Read(Span<char> buffer) => Decode(source.Read(buffer), buffer);

    public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
    {
        var count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        return Decode(count, buffer.Span);
    }

    private static int Decode(int value) => value < 0 ? value : value & Mask;

    private static int Decode(int count, Span<char> buffer)
    {
        for (var index = 0; index < count; index++) buffer[index] = (char)(buffer[index] & Mask);
        return count;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) source.Dispose();
        base.Dispose(disposing);
    }
}
