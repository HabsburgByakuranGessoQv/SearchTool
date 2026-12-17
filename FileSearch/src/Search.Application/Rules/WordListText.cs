using System.Text;
using Search.Contracts;

namespace Search.Application;

/// <summary>Decodes bounded word-list input without opening a file or changing its bytes.</summary>
public static class WordListText
{
    static WordListText() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static (WordListEntry[] Entries, string Encoding) Read(byte[] bytes, WordListEncoding requested,
        WordListKind kind, CancellationToken token)
    {
        var document = ReadDocument(bytes, requested, kind, token);
        return (document.Entries, document.Encoding);
    }

    internal static (string Text, WordListEntry[] Entries, string Encoding, Encoding Codec, int Preamble) ReadDocument(byte[] bytes, WordListEncoding requested,
        WordListKind kind, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is < 1 or > WordListContract.MaximumBytes || !Enum.IsDefined(kind) || !Enum.IsDefined(requested))
            throw new ArgumentException("词表原文格式无效，请重新导入。");
        var (text, encoding, codec, preamble) = Decode(bytes, requested);
        if (requested == WordListEncoding.Automatic && text.Contains('\0'))
            throw new InvalidDataException("词表文字格式无法确认，请选择正确的文字格式后重试。");
        return (text, ParseLines(text, kind, token), encoding, codec, preamble);
    }

    internal static (byte[] Bytes, WordListEncoding Encoding, int Preamble) ReplaceLines(byte[] bytes, WordListEncoding encoding,
        WordListEntry[] replacements, CancellationToken token)
    {
        var document = ReadDocument(bytes, encoding, WordListKind.Content, token);
        if (replacements is not { Length: >= 1 and <= WordListContract.MaximumContentEntries }) throw InvalidReplacement();
        var original = document.Entries.ToDictionary(entry => entry.Line, entry => entry.Text);
        var edits = new Dictionary<int, string>();
        foreach (var replacement in replacements)
        {
            token.ThrowIfCancellationRequested();
            if (replacement is null || !original.ContainsKey(replacement.Line) || replacement.Text is null ||
                replacement.Text.Length > 4096 || replacement.Text.Contains('\r') || replacement.Text.Contains('\n') || replacement.Text.Contains('\0') ||
                !PreviewLayoutContract.WellFormed(replacement.Text) || !edits.TryAdd(replacement.Line, replacement.Text))
                throw InvalidReplacement();
        }
        token.ThrowIfCancellationRequested();

        using var output = new MemoryStream(bytes.Length);
        output.Write(bytes, 0, document.Preamble);
        var carriageReturn = document.Codec.GetBytes("\r");
        var lineFeed = document.Codec.GetBytes("\n");
        var previousWasCarriageReturn = false;
        var line = 1;
        foreach (var range in ReadByteLines(bytes, document.Codec, document.Preamble, token))
        {
            var content = range.Content(bytes);
            if (edits.Remove(line, out var replacement) && replacement != original[line])
            {
                try { content = document.Codec.GetBytes(replacement); }
                catch (EncoderFallbackException error)
                { throw new ArgumentException($"第 {line:N0} 行包含原编码无法保存的字符。", error); }
            }
            previousWasCarriageReturn = WriteEditedLine(output, content, range.Ending(bytes), carriageReturn, lineFeed, previousWasCarriageReturn);
            line++;
        }
        if (edits.Count != 0) throw InvalidReplacement();
        return (output.ToArray(), ExplicitEncoding(document.Codec), document.Preamble);
    }

    internal static (byte[] Bytes, WordListEncoding Encoding, int Preamble) ReplaceDocument(byte[] bytes, WordListEncoding encoding,
        byte[] replacement, CancellationToken token)
    {
        CheckEditSize(replacement.Length);
        var document = ReadDocument(bytes, encoding, WordListKind.Content, token);
        var codec = document.Codec;
        string text;
        try { text = codec.GetString(replacement); }
        catch (DecoderFallbackException error) { throw new ArgumentException("编辑内容与词表编码不一致。", error); }
        if (text.Contains('\0')) throw InvalidReplacement();
        _ = ParseLines(text, WordListKind.Content, token);
        var original = ReadByteLines(bytes, codec, document.Preamble, token).ToArray();
        var draft = ReadByteLines(replacement, codec, 0, token).ToArray();
        var originalText = ReadLineText(bytes, original);
        var draftText = ReadLineText(replacement, draft);
        var sources = new int[draft.Length];
        Array.Fill(sources, -1);
        var used = new bool[original.Length];

        // Anchor the ends first so inserting or deleting duplicate entries doesn't move unchanged lines at either edge.
        var first = 0;
        var oldEnd = original.Length;
        var newEnd = draft.Length;
        while (first < oldEnd && first < newEnd && originalText[first] == draftText[first]) { Match(first, first); first++; }
        while (first < oldEnd && first < newEnd && originalText[oldEnd - 1] == draftText[newEnd - 1]) Match(--newEnd, --oldEnd);
        if (oldEnd == newEnd)
            for (var index = first; index < newEnd; index++)
                if (originalText[index] == draftText[index]) Match(index, index);

        var available = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        for (var index = first; index < oldEnd; index++)
        {
            token.ThrowIfCancellationRequested();
            if (used[index]) continue;
            if (!available.TryGetValue(originalText[index], out var queue)) available[originalText[index]] = queue = new();
            queue.Enqueue(index);
        }
        for (var index = first; index < newEnd; index++)
        {
            token.ThrowIfCancellationRequested();
            if (sources[index] < 0 && available.TryGetValue(draftText[index], out var queue) && queue.TryDequeue(out var match))
                Match(index, match);
        }

        using var output = new MemoryStream(bytes.Length);
        output.Write(bytes, 0, document.Preamble);
        var carriageReturn = codec.GetBytes("\r");
        var lineFeed = codec.GetBytes("\n");
        var previousWasCarriageReturn = false;
        for (var index = 0; index < draft.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var row = draft[index];
            var sourceIndex = sources[index];
            var content = sourceIndex >= 0 ? original[sourceIndex].Content(bytes) : row.Content(replacement);
            var ending = row.Ending(replacement);
            var endingIndex = sourceIndex >= 0 ? sourceIndex : oldEnd == newEnd && !used[index] ? index : -1;
            if (!ending.IsEmpty && endingIndex >= 0 && original[endingIndex].HasEnding)
                ending = original[endingIndex].Ending(bytes);
            previousWasCarriageReturn = WriteEditedLine(output, content, ending, carriageReturn, lineFeed, previousWasCarriageReturn);
        }
        return (output.ToArray(), ExplicitEncoding(codec), document.Preamble);

        string[] ReadLineText(byte[] input, ByteLine[] ranges)
        {
            var lines = new string[ranges.Length];
            for (var index = 0; index < lines.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                lines[index] = codec.GetString(ranges[index].Content(input));
            }
            return lines;
        }

        void Match(int target, int source)
        {
            token.ThrowIfCancellationRequested();
            sources[target] = source;
            used[source] = true;
        }
    }

    internal static (byte[] Bytes, WordListEntry[] Entries, WordListEntry[] OutputEntries, string Label, WordListEncoding Encoding) SelectLines(
        byte[] bytes, WordListEncoding encoding, int? expectedPreamble, IReadOnlySet<int> lines, CancellationToken token)
    {
        var document = ReadDocument(bytes, encoding, WordListKind.Content, token);
        if (expectedPreamble is { } preamble && document.Preamble != preamble)
            throw new ArgumentException("修改后的开头与编码标记冲突，请检查第一行。");
        var chosen = new List<WordListEntry>();
        foreach (var entry in document.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (lines.Contains(entry.Line)) chosen.Add(entry);
        }
        token.ThrowIfCancellationRequested();
        var entries = chosen.ToArray();
        if (entries.Length != lines.Count) throw new ArgumentException("所选范围有空行或条目已变化，请重新勾选。");

        using var output = new MemoryStream(bytes.Length);
        output.Write(bytes, 0, document.Preamble);
        var line = 1;
        foreach (var range in ReadByteLines(bytes, document.Codec, document.Preamble, token))
            if (lines.Contains(line++)) output.Write(bytes, range.Start, range.Next - range.Start);
        var selected = output.ToArray();
        var format = ExplicitEncoding(document.Codec);
        var verified = ReadDocument(selected, format, WordListKind.Content, token);
        if (verified.Preamble != document.Preamble || !verified.Entries.Select(entry => entry.Text).SequenceEqual(entries.Select(entry => entry.Text)))
            throw new ArgumentException("所选内容另存后会改变文字，请检查第一条的编码标记。");
        return (selected, entries, verified.Entries, document.Encoding, format);
    }

    private static IEnumerable<ByteLine> ReadByteLines(byte[] bytes, Encoding codec, int preamble, CancellationToken token)
    {
        // In all supported encodings CR and LF have fixed-width, aligned representations.
        var carriageReturn = codec.GetBytes("\r");
        var lineFeed = codec.GetBytes("\n");
        var step = lineFeed.Length;
        var start = preamble;
        for (var offset = start; offset < bytes.Length; offset += step)
        {
            if (((offset - preamble) & 4095) == 0) token.ThrowIfCancellationRequested();
            var isCarriageReturn = bytes.AsSpan(offset).StartsWith(carriageReturn);
            if (!isCarriageReturn && !bytes.AsSpan(offset).StartsWith(lineFeed)) continue;
            token.ThrowIfCancellationRequested();
            var next = offset + step;
            if (isCarriageReturn && bytes.AsSpan(next).StartsWith(lineFeed)) next += step;
            yield return new(start, offset, next);
            start = next;
            offset = next - step;
        }
        if (start < bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            yield return new(start, bytes.Length, bytes.Length);
        }
    }

    private static WordListEncoding ExplicitEncoding(Encoding codec) => codec.CodePage switch
    {
        65001 => WordListEncoding.Utf8,
        1200 => WordListEncoding.Utf16LittleEndian,
        1201 => WordListEncoding.Utf16BigEndian,
        12000 => WordListEncoding.Utf32LittleEndian,
        12001 => WordListEncoding.Utf32BigEndian,
        54936 => WordListEncoding.Chinese,
        _ => throw InvalidReplacement()
    };

    private static void CheckEditSize(long length)
    {
        if (length > WordListContract.MaximumBytes) throw new ArgumentException("编辑后的词表过大，请减少文字后重试。");
    }

    private static bool WriteEditedLine(MemoryStream output, ReadOnlySpan<byte> content, ReadOnlySpan<byte> ending,
        ReadOnlySpan<byte> carriageReturn, ReadOnlySpan<byte> lineFeed, bool previousWasCarriageReturn)
    {
        var separateEmptyLine = previousWasCarriageReturn && content.IsEmpty && ending.SequenceEqual(lineFeed);
        CheckEditSize(output.Length + content.Length + ending.Length + (separateEmptyLine ? carriageReturn.Length : 0));
        output.Write(content);
        // Keep a following empty LF line distinct from the preceding standalone CR.
        if (separateEmptyLine) output.Write(carriageReturn);
        output.Write(ending);
        return ending.SequenceEqual(carriageReturn);
    }

    private readonly record struct ByteLine(int Start, int End, int Next)
    {
        public bool HasEnding => End != Next;
        public ReadOnlySpan<byte> Content(byte[] bytes) => bytes.AsSpan(Start, End - Start);
        public ReadOnlySpan<byte> Ending(byte[] bytes) => bytes.AsSpan(End, Next - End);
    }

    private static ArgumentException InvalidReplacement() => new("词表行号或文字无效，请核对后再保存。");

    private static WordListEntry[] ParseLines(string text, WordListKind kind, CancellationToken cancellationToken)
    {
        var limit = kind == WordListKind.Name ? 64 : WordListContract.MaximumContentEntries;
        var lengthLimit = kind == WordListKind.Name ? 1024 : 4096;
        var characterLimit = kind == WordListKind.Name ? 8192 : 1048576;
        var characters = 0;
        var entries = new List<WordListEntry>();
        using var input = new StringReader(text);
        var line = 0;
        while (input.ReadLine() is { } value)
        {
            cancellationToken.ThrowIfCancellationRequested(); ++line;
            if (value.Length == 0) continue;
            if (entries.Count >= limit)
                throw new InvalidDataException($"词表最多包含 {limit:N0} 条，第 {line:N0} 行未读取；请拆分词表后重试。");
            if (value.Length > lengthLimit)
                throw new InvalidDataException($"词表第 {line:N0} 行超过 {lengthLimit:N0} 个字符；请缩短或拆分后重试。");
            if ((characters += value.Length) > characterLimit)
                throw new InvalidDataException($"词表文字总量超过 {characterLimit:N0} 个字符，第 {line:N0} 行未读取；请拆分词表后重试。");
            entries.Add(new(line, value));
        }
        if (entries.Count == 0) throw new InvalidDataException("词表中没有可用的词语，空行不会作为条件。");
        return entries.ToArray();
    }

    private static (string Text, string Encoding, Encoding Codec, int Preamble) Decode(byte[] bytes, WordListEncoding requested)
    {
        var skip = 0;
        Encoding? encoding = null;
        string? label = null;
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe, 0x00, 0x00 })) { encoding = new UTF32Encoding(false, false, true); label = "UTF-32 LE"; skip = 4; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0x00, 0x00, 0xfe, 0xff })) { encoding = new UTF32Encoding(true, false, true); label = "UTF-32 BE"; skip = 4; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) { encoding = new UTF8Encoding(false, true); label = "UTF-8"; skip = 3; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })) { encoding = new UnicodeEncoding(false, false, true); label = "UTF-16 LE"; skip = 2; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xfe, 0xff })) { encoding = new UnicodeEncoding(true, false, true); label = "UTF-16 BE"; skip = 2; }
        if (encoding is null)
        {
            (encoding, label) = requested switch
            {
                WordListEncoding.Utf8 => (new UTF8Encoding(false, true), "UTF-8"),
                WordListEncoding.Utf16LittleEndian => (new UnicodeEncoding(false, false, true), "UTF-16 LE"),
                WordListEncoding.Utf16BigEndian => (new UnicodeEncoding(true, false, true), "UTF-16 BE"),
                WordListEncoding.Utf32LittleEndian => (new UTF32Encoding(false, false, true), "UTF-32 LE"),
                WordListEncoding.Utf32BigEndian => (new UTF32Encoding(true, false, true), "UTF-32 BE"),
                WordListEncoding.Chinese => (Chinese(), "GB18030"),
                WordListEncoding.Automatic => (null, null),
                _ => throw new ArgumentException("词表编码无效。")
            };
        }
        try
        {
            if (encoding is not null) return (encoding.GetString(bytes, skip, bytes.Length - skip), label!, encoding, skip);
            var utf8 = new UTF8Encoding(false, true);
            try { return (utf8.GetString(bytes), "UTF-8", utf8, 0); }
            catch (DecoderFallbackException)
            {
                var chinese = Chinese();
                return (chinese.GetString(bytes), "GB18030", chinese, 0);
            }
        }
        catch (DecoderFallbackException error) { throw new InvalidDataException("词表编码无法完整读取，请检查文件或选择正确编码。", error); }
    }

    private static Encoding Chinese() => Encoding.GetEncoding("GB18030", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
}
