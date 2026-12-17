using System.Text;

namespace Search.Worker;

// An internal streaming UTF-8 slice. It deliberately rejects invalid UTF-8 and
// boundaries that split a surrogate pair. The parent must authenticate the full
// source digest before allowing this data to leave the local sandbox.
internal sealed class McpUtf8Slice
{
    private readonly Decoder decoder = new UTF8Encoding(false, true).GetDecoder();
    private readonly long start;
    private readonly int maximum;
    private readonly StringBuilder selected = new();
    private long position;
    private bool first = true, ended, more;

    internal McpUtf8Slice(long start, int maximum)
    {
        if (start < 0 || maximum is < 1 or > 65536) throw new ArgumentOutOfRangeException();
        this.start = start; this.maximum = maximum;
    }

    internal void Append(ReadOnlySpan<byte> bytes, bool final)
    {
        if (ended) throw new InvalidOperationException();
        Span<char> chars = stackalloc char[4096];
        do
        {
            decoder.Convert(bytes, chars, final, out var used, out var written, out var complete);
            bytes = bytes[used..];
            foreach (var character in chars[..written])
            {
                if (first) { first = false; if (character == '\uFEFF') continue; }
                if (position == start && char.IsLowSurrogate(character)) throw new InvalidDataException("位置不能拆分字符。");
                if (position >= start && selected.Length < maximum) selected.Append(character);
                else if (position >= start) more = true;
                position = checked(position + 1);
            }
            chars.Clear();
            if (complete) break;
            if (used == 0 && written == 0) throw new InvalidDataException("文本解码未推进。");
        } while (true);
        if (final)
        {
            ended = true;
            if (start > position) throw new InvalidDataException("位置超出文本范围。");
            if (selected.Length > 0 && char.IsHighSurrogate(selected[^1]))
            {
                if (selected.Length == 1) throw new InvalidDataException("长度不足以容纳完整字符。");
                selected.Length--; more = true;
            }
        }
    }

    internal (string Text, bool HasMore) Result()
    {
        if (!ended) throw new InvalidOperationException();
        return (selected.ToString(), more);
    }
}
