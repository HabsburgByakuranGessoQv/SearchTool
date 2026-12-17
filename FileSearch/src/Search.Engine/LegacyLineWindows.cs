namespace Search.Engine;

/// <summary>Tracks the legacy word windows without changing the source text or its offsets.</summary>
internal sealed class LegacyLineWindows(int length, TextLineBreaks breaks)
{
    internal const int LookAround = 39;
    private readonly List<Window> windows = [];
    private long committedWindowStart;
    private bool previousCr;

    internal readonly record struct Window(int Start, int End);

    internal void Prepare(string block, long baseOffset, int starts, CancellationToken token, LegacyByteSeams? byteSeams)
    {
        windows.Clear();
        var text = block.AsSpan();
        var start = checked((int)(committedWindowStart - baseOffset));
        var scan = 0;
        while (scan < text.Length)
        {
            token.ThrowIfCancellationRequested();
            var relative = text[scan..].IndexOfAny('\r', '\n');
            if (relative < 0) break;
            var separator = scan + relative;
            scan = separator + 1;
            if (!breaks.IsSeparatorAt(text, separator, previousCr)) continue;
            AddLine(text, start, separator, starts, byteSeams);
            start = scan;
            if (start > starts) return;
        }
        AddLine(text, start, text.Length, starts, byteSeams);
    }

    private void AddLine(ReadOnlySpan<char> text, int start, int end, int starts, LegacyByteSeams? byteSeams)
    {
        while (start <= starts)
        {
            var cut = start + length;
            var windowEnd = Math.Min(end, cut + LookAround);
            windowEnd = byteSeams?.ClipEnd(cut, windowEnd, text) ?? windowEnd;
            windows.Add(new(start, windowEnd));
            if (cut >= end || cut - LookAround > starts) break;

            var before = Math.Max(0, cut - LookAround);
            var backwardEnd = Math.Min(cut + 1, windowEnd);
            var split = backwardEnd <= before ? -1 : text[before..backwardEnd].LastIndexOfAny(' ', '\t');
            if (split >= 0) start = before + split;
            else
            {
                var after = Math.Max(0, cut + 1);
                split = after >= windowEnd ? -1 : text[after..windowEnd].IndexOfAny(' ', '\t');
                start = split < 0 ? Math.Max(0, cut) : after + split;
            }
        }
    }

    internal (int NextStart, int End) BoundsAt(int position)
    {
        var index = WindowIndex(position);
        var window = windows[index];
        var next = index + 1 < windows.Count ? windows[index + 1].Start : int.MaxValue;
        return (next, window.End);
    }

    internal void Advance(string block, long baseOffset, int starts)
    {
        if (starts == 0) return;
        committedWindowStart = checked(baseOffset + windows[WindowIndex(starts)].Start);
        previousCr = block[starts - 1] == '\r';
    }

    private int WindowIndex(int position)
    {
        var low = 0;
        var high = windows.Count;
        while (low + 1 < high)
        {
            var middle = low + (high - low) / 2;
            if (windows[middle].Start <= position) low = middle;
            else high = middle;
        }
        return low;
    }
}
