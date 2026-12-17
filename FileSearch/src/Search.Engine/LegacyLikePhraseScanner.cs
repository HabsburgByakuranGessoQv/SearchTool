namespace Search.Engine;

/// <summary>Tracks bounded, same-line candidates for an imported legacy LIKE phrase.</summary>
internal sealed class LegacyLikePhraseScanner : ILegacyLikeScanner
{
    private readonly string pattern;
    private readonly int edits, wordLimit;
    private readonly bool matchCase;
    private readonly Func<long, int, bool> emit;
    private readonly char[] history, candidate;
    private readonly int[] previousPrevious, previous, current;
    private readonly Queue<long> starts = new();
    private long readOffset;
    private bool inWord, completed, pendingHigh;
    public bool InvalidUtf16 { get; private set; }
    public long Watermark => completed ? long.MaxValue : starts.Count > 0 ? starts.Peek() : readOffset;

    internal LegacyLikePhraseScanner(string pattern, int profile, bool matchCase, Func<long, int, bool> emit)
    {
        this.pattern = pattern;
        this.matchCase = matchCase;
        this.emit = emit;
        edits = LegacyLikeDistance.MaximumEdits(pattern.Length, profile);
        history = new char[pattern.Length + edits];
        candidate = new char[history.Length];
        previousPrevious = new int[pattern.Length + 1];
        previous = new int[pattern.Length + 1];
        current = new int[pattern.Length + 1];
        var wasWord = false;
        foreach (var value in pattern)
        {
            var word = !LegacyLikeWordScanner.IsSeparator(value);
            if (word && !wasWord) wordLimit++;
            wasWord = word;
        }
    }

    public void Append(ReadOnlySpan<char> text, long offset, CancellationToken cancellationToken)
    {
        if (completed || offset != readOffset) throw new InvalidOperationException("旧版相似文字读取顺序无效。");
        for (var index = 0; index < text.Length; index++)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var position = checked(offset + index);
            var value = text[index];
            if (pendingHigh && !char.IsLowSurrogate(value) || char.IsLowSurrogate(value) && !pendingHigh) InvalidUtf16 = true;
            pendingHigh = char.IsHighSurrogate(value);
            var separator = LegacyLikeWordScanner.IsSeparator(value);
            if (separator && inWord) FinishWord(position, cancellationToken);
            if (value is '\r' or '\n') { starts.Clear(); inWord = false; }
            else if (!separator && !inWord)
            {
                starts.Enqueue(position);
                while (starts.Count > wordLimit) starts.Dequeue();
                inWord = true;
            }
            while (starts.Count > 0 && position - starts.Peek() >= history.Length) starts.Dequeue();
            history[(int)(position % history.Length)] = value;
        }
        readOffset = checked(offset + text.Length);
    }

    public void Complete(bool complete, CancellationToken cancellationToken)
    {
        if (completed) return;
        if (pendingHigh) InvalidUtf16 = true;
        if (complete && inWord) FinishWord(readOffset, cancellationToken);
        completed = true;
    }

    private void FinishWord(long end, CancellationToken cancellationToken)
    {
        inWord = false;
        var inspected = 0;
        foreach (var start in starts)
        {
            if ((inspected++ & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
            var length = checked((int)(end - start));
            if (length < pattern.Length - edits) break;
            if (length <= 0 || length > candidate.Length) continue;
            for (var index = 0; index < length; index++) candidate[index] = history[(int)((start + index) % history.Length)];
            if (!WellFormed(candidate.AsSpan(0, length))) continue;
            if (!LegacyLikeDistance.WithinLimit(pattern, candidate.AsSpan(0, length), edits, matchCase,
                cancellationToken, previousPrevious, previous, current)) continue;
            if (!emit(start, length)) continue;
            starts.Clear();
            break;
        }
    }

    private static bool WellFormed(ReadOnlySpan<char> text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (char.IsHighSurrogate(text[index]))
            {
                if (++index >= text.Length || !char.IsLowSurrogate(text[index])) return false;
            }
            else if (char.IsLowSurrogate(text[index])) return false;
        }
        return true;
    }
}
