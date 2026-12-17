namespace Search.Engine;

public enum LegacyTextByteLayout { None, Utf8WithMark, Utf16WithMark }

/// <summary>Identifies the original byte layout of a sequential decoded text reader.</summary>
public interface ILegacyTextByteLayoutReader
{
    LegacyTextByteLayout LegacyByteLayout { get; }
}

// Only a complete isolated line with a confirmed origin may use this contract.
internal interface ILegacyTextByteOriginReader : ILegacyTextByteLayoutReader
{
    long LegacyByteOrigin { get; }
    long LegacyLineCharacters { get; }
    bool LegacyLineHasCrLf { get; }
}

// Coordinates are relative to the current matching block, with the byte-order mark excluded.
internal sealed class LegacyByteSeams
{
    private const int ChunkUnits = 32 * 1024;
    private readonly List<int> offsets = [];
    private readonly LegacyTextByteLayout layout;
    private readonly long utf16Origin;
    private readonly long? isolatedCharacters;
    private readonly bool isolatedCrLf;
    private long committedUtf8Bytes;

    internal LegacyByteSeams(LegacyTextByteLayout layout, long byteOrigin = 0, long? lineCharacters = null, bool lineHasCrLf = false)
    {
        if (byteOrigin < 0 || lineCharacters < 0 || lineHasCrLf && lineCharacters is null ||
            layout == LegacyTextByteLayout.Utf16WithMark && byteOrigin % 2 != 0 ||
            layout is not (LegacyTextByteLayout.Utf8WithMark or LegacyTextByteLayout.Utf16WithMark))
            throw new ArgumentException("正文的原始字节位置无法确认。");
        this.layout = layout;
        utf16Origin = byteOrigin / 2;
        committedUtf8Bytes = byteOrigin;
        isolatedCharacters = lineCharacters;
        isolatedCrLf = lineHasCrLf;
    }

    internal void Prepare(ReadOnlySpan<char> text, long baseOffset, CancellationToken token)
    {
        offsets.Clear();
        if (layout == LegacyTextByteLayout.Utf16WithMark)
        {
            var remainder = (baseOffset % ChunkUnits + utf16Origin % ChunkUnits) % ChunkUnits;
            var first = remainder == 0 && (baseOffset > 0 || utf16Origin > 0) ? 0 : ChunkUnits - (int)remainder;
            for (var offset = first; offset <= text.Length; offset += ChunkUnits) offsets.Add(offset);
            if (IsLineEnd(baseOffset, text.Length) && (remainder + text.Length) % ChunkUnits == ChunkUnits - 1)
                offsets.Add(text.Length + 1);
            return;
        }

        var bytes = committedUtf8Bytes;
        var remaining = ChunkUnits - bytes % ChunkUnits;
        if (bytes > 0 && remaining == ChunkUnits)
            offsets.Add(!text.IsEmpty && char.IsLowSurrogate(text[0]) ? 1 : 0);
        for (var index = 0; index < text.Length; index++)
        {
            if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
            var value = text[index];
            var width = Utf8Width(value);
            bytes = checked(bytes + width);
            if (width < remaining) { remaining -= width; continue; }
            var offset = width == remaining ? index + (char.IsHighSurrogate(value) ? 2 : 1) : index;
            if (offset <= text.Length) offsets.Add(offset);
            remaining += ChunkUnits - width;
        }
        if (IsLineEnd(baseOffset, text.Length) && bytes % ChunkUnits == ChunkUnits - 1)
            offsets.Add(text.Length + 1);
    }

    private bool IsLineEnd(long baseOffset, int length) => isolatedCrLf && isolatedCharacters is { } total &&
        baseOffset >= 0 && baseOffset <= total && length == total - baseOffset;

    internal int ClipEnd(int cut, int end, ReadOnlySpan<char> text)
    {
        foreach (var offset in offsets)
        {
            if (offset < cut) continue;
            if (offset == cut) return Math.Min(end, offset);
            if (offset <= end) return offset - 1;
            // A CR at the last unit of the chunk and its LF in the next chunk
            // also consume the extra terminal unit in the reference reader.
            if (cut < end && offset == end + 1 &&
                (offset < text.Length && text[end] == '\r' && text[offset] == '\n' ||
                 isolatedCrLf && end == text.Length && offset == text.Length + 1))
                return end - 1;
            break;
        }
        return end;
    }

    internal void Advance(ReadOnlySpan<char> consumed, CancellationToken token)
    {
        if (layout != LegacyTextByteLayout.Utf8WithMark) return;
        long bytes = 0;
        for (var index = 0; index < consumed.Length; index++)
        {
            if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
            bytes += Utf8Width(consumed[index]);
        }
        committedUtf8Bytes = checked(committedUtf8Bytes + bytes);
    }

    // A strict UTF-8 decoder delivers paired surrogates. Charge all four bytes to
    // the first code unit so an engine block may commit between the two units.
    private static int Utf8Width(char value) => value < '\u0080' ? 1 : value < '\u0800' ? 2 :
        char.IsHighSurrogate(value) ? 4 : char.IsLowSurrogate(value) ? 0 : 3;
}
