using System.Buffers;
using System.Text;

namespace Search.Engine;

public sealed partial class CompiledCondition
{
    private readonly record struct NearPair(int Left, int Right, int Gap, int RootIndex, bool Positive, BodyLineRange? Nested, bool SeparateTerms)
    {
        internal ulong Root => 1UL << RootIndex;
    }
    private readonly record struct NearLink(int Pair, int Partner, int Cursor);

    // Both sides of a position are available before it is emitted, so normal match ordering
    // and per-line evidence routing do not need a second pass over the source.
    private sealed class NearWindow(CompiledCondition owner, Func<long, int, bool>? occurrenceAllowed)
    {
        private readonly int[] next = new int[owner.nearPairs.Length * 2];
        private char[] buffer = [];
        private long[]? historyLines;
        private int prefix;
        private int historyLength;
        private int textLength;
        private long absoluteStart;
        private bool completeEnd;
        private LineScopeCursor? scope;

        internal void Prepare(string block, long offset, bool complete, LineScopeCursor? lines)
        {
            prefix = historyLength;
            textLength = prefix + block.Length;
            if (buffer.Length < textLength) Array.Resize(ref buffer, Math.Max(textLength, buffer.Length * 2));
            block.AsSpan().CopyTo(buffer.AsSpan(prefix));
            absoluteStart = offset - prefix;
            completeEnd = complete;
            scope = (owner.nearRoots & (owner.scopedRoots | owner.lineByLineRoots | owner.nestedLineRoots)) == 0 ? null : lines;
            if (scope is not null) historyLines ??= new long[owner.nearHistory];
            Array.Fill(next, -2);
        }

        internal void Advance(int committed)
        {
            if (committed == 0) return;
            var end = prefix + committed;
            var start = Math.Max(0, end - owner.nearHistory);
            if (historyLines is not null)
            {
                var carried = Math.Max(0, prefix - start);
                if (carried != 0) Array.Copy(historyLines, start, historyLines, 0, carried);
                for (var index = carried; index < end - start; index++)
                    historyLines[index] = scope!.LineAt(start + index - prefix);
            }
            historyLength = end - start;
            buffer.AsSpan(start, historyLength).CopyTo(buffer);
        }

        internal bool HasPartner(NearLink link, NearPair pair, int offset, int length, CancellationToken token)
        {
            var first = prefix + offset;
            var last = first + length;
            var partner = owner.words[link.Partner];
            var minimum = Math.Max(0, first - pair.Gap - partner.Length);
            var maximum = Math.Min(textLength - partner.Length, last + pair.Gap);
            if (minimum > maximum) return false;

            var comparison = owner.comparisons[link.Partner];
            var candidate = next[link.Cursor];
            if (candidate == -1) return false;
            if (candidate < minimum) next[link.Cursor] = candidate = Find(partner, minimum, comparison);
            while (candidate >= 0 && candidate <= maximum)
            {
                token.ThrowIfCancellationRequested();
                var partnerEnd = candidate + partner.Length;
                if (pair.SeparateTerms && candidate < last && partnerEnd > first)
                {
                    candidate = Find(partner, last, comparison);
                    continue;
                }
                if ((candidate != first || partnerEnd != last) &&
                    (!owner.wholeWords[link.Partner] || IsWhole(candidate, partnerEnd)))
                {
                    var start = Math.Min(first, candidate);
                    var end = Math.Max(last, partnerEnd);
                    if (IsInScope(pair, start, end) &&
                        occurrenceAllowed?.Invoke(absoluteStart + candidate, partner.Length) != false &&
                        occurrenceAllowed?.Invoke(absoluteStart + start, end - start) != false) return true;
                }
                candidate = Find(partner, candidate + 1, comparison);
            }
            return false;
        }

        private int Find(string partner, int start, StringComparison comparison)
        {
            var local = buffer.AsSpan(start, textLength - start).IndexOf(partner.AsSpan(), comparison);
            return local < 0 ? -1 : start + local;
        }

        private bool IsInScope(NearPair pair, int start, int end)
        {
            var perLine = (pair.Root & owner.lineByLineRoots) != 0;
            var lines = pair.Nested ?? owner.bodyLines[pair.RootIndex];
            if (scope is null || !perLine && lines is null) return true;
            var first = LineAt(start);
            var last = LineAt(end - 1);
            if (perLine && first != last) return false;
            return lines is null || first >= lines.First && (lines.Last is null || last <= lines.Last);
        }

        private long LineAt(int position) => position < prefix
            ? historyLines![position] : scope!.LineAt(position - prefix);

        private bool IsWhole(int start, int end)
        {
            if (start == 0)
            {
                if (absoluteStart != 0) return false;
            }
            else if (Rune.DecodeLastFromUtf16(buffer.AsSpan(0, start), out var previous, out _) == OperationStatus.Done &&
                UnicodeWordCharacters.IsWord(previous)) return false;
            if (end == textLength) return completeEnd;
            return Rune.DecodeFromUtf16(buffer.AsSpan(end, textLength - end), out var nextWord, out _) != OperationStatus.Done ||
                !UnicodeWordCharacters.IsWord(nextWord);
        }
    }
}
