using System.Numerics;

namespace Search.Engine;

public sealed partial class CompiledCondition
{
    private readonly record struct RuleFacts(MatchSource[]? Found, ulong[]? ScopedBody, ulong Root, MatchSource Allowed,
        bool[]? NearMatches = null, long FirstLine = 1, long LastLine = 0, bool PerLine = false)
    {
        public MatchSource Get(int id) =>
            ((Found?[id] ?? MatchSource.None) | (ScopedBody is not null && (ScopedBody[id] & Root) != 0 ? MatchSource.Body : MatchSource.None)) & Allowed;
    }

    private static BodyLineRange Intersect(BodyLineRange? outer, BodyLineRange inner) =>
        outer is null ? inner : new(Math.Max(outer.First, inner.First),
            outer.Last is { } end && (inner.Last is null || end < inner.Last) ? end : inner.Last);

    private static bool Intersects(BodyLineRange range, long first, long last) =>
        range.First <= last && (range.Last is not { } end || end >= range.First && first <= end);

    private static void AddBoundaries(SortedSet<long> boundaries, BodyLineRange range)
    {
        if (range.Last < range.First) return;
        boundaries.Add(range.First);
        if (range.Last is { } end) boundaries.Add((long)end + 1);
    }

    // The next block can repeat the unconsumed suffix. Move the cursor only by the committed prefix.
    private sealed class LineScopeCursor(BodyLineRange?[] scopes, ulong scopedRoots, TextLineBreaks breaks,
        long initialLine = 1, bool isolatedLine = false)
    {
        private int[] lines = [];
        private int blockLength;
        private long nextLine = initialLine;
        private bool previousCr;
        internal long LastObserved { get; private set; } = isolatedLine ? initialLine : 0;
        internal long LastClosed { get; private set; } = isolatedLine ? initialLine - 1 : 0;

        internal void Prepare(string block, CancellationToken token)
        {
            blockLength = block.Length;
            if (lines.Length < block.Length) Array.Resize(ref lines, block.Length);
            var line = 0;
            var cr = previousCr;
            var text = block.AsSpan();
            for (var index = 0; index < block.Length; index++)
            {
                if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
                var character = block[index];
                var trailingLf = cr && character == '\n';
                lines[index] = trailingLf ? line - 1 : line;
                if (!trailingLf && breaks.IsSeparatorAt(text, index, previousCr)) line++;
                cr = character == '\r';
            }
        }

        internal void Advance(string block, int count)
        {
            if (count == 0) return;
            LastObserved = nextLine + lines[count - 1];
            var tail = block[count - 1];
            nextLine = breaks.IsSeparatorAt(block.AsSpan(), count - 1, previousCr) ? LastObserved + 1 : LastObserved;
            LastClosed = nextLine - 1;
            previousCr = tail == '\r';
        }

        internal long LineAt(int offset) => nextLine + lines[offset];

        internal bool Contains(BodyLineRange range, int offset, int length)
        {
            ValidateSpan(offset, length);
            return LineAt(offset) >= range.First && (range.Last is null || LineAt(offset + length - 1) <= range.Last);
        }

        internal bool IsTextOnOneLine(string block, int offset, int length)
        {
            ValidateSpan(offset, length);
            var end = offset + length - 1;
            return lines[offset] == lines[end] && !breaks.IsSeparatorAt(block.AsSpan(), end, previousCr);
        }

        internal ulong Filter(ulong roots, int offset, int length)
        {
            var pending = roots & scopedRoots;
            while (pending != 0)
            {
                var index = BitOperations.TrailingZeroCount(pending);
                var bit = 1UL << index;
                var scope = scopes[index]!;
                if (!Contains(scope, offset, length))
                    roots &= ~bit;
                pending &= ~bit;
            }
            return roots;
        }

        private void ValidateSpan(int offset, int length)
        {
            if (offset < 0 || length < 1 || offset > blockLength - length)
                throw new InvalidDataException("正文行位置超出读取范围。");
        }
    }
}
