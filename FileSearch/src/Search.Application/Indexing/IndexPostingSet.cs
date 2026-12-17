#if SEARCHTOOL_HYBRID_INDEX_POSTINGS_EXPERIMENT
namespace Search.Application.Indexing;

// Immutable generation-local set. The builder has already verified sorted
// distinct ordinals and bounded their universe; no mutable arrays escape.
internal readonly struct IndexPostingSet
{
    private readonly int[]? ordinals;
    private readonly ulong[]? bitmap;
    internal int Count { get; }
    internal long PayloadBytes => ordinals is not null ? (long)ordinals.Length * sizeof(int) : (long)bitmap!.Length * sizeof(ulong);
    internal bool IsDense => bitmap is not null;
    internal int[] Sparse => ordinals ?? throw new InvalidOperationException("Not a sparse posting.");
    internal static readonly IndexPostingSet Empty = new([], null, 0);

    private IndexPostingSet(int[]? ordinals, ulong[]? bitmap, int count)
    { this.ordinals = ordinals; this.bitmap = bitmap; Count = count; }
    internal static IndexPostingSet FromSparse(int[] source) => new(source, null, source.Length);
    private bool SameStorage(IndexPostingSet other) =>
        ordinals is not null ? ReferenceEquals(ordinals, other.ordinals) : ReferenceEquals(bitmap, other.bitmap);

    internal static IndexPostingSet Freeze(List<int> source, int documents, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source.Count == 0) return Empty;
        var words = (documents + 63) / 64;
        // Save at least half the payload; a global bitmap is never selected
        // for a sparse set just because another term is dense.
        if (8L * words <= 2L * source.Count)
        {
            var bits = new ulong[words];
            for (var i = 0; i < source.Count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var ordinal = source[i];
                bits[ordinal >> 6] |= 1UL << (ordinal & 63);
            }
            return new(null, bits, source.Count);
        }
        return new(source.ToArray(), null, source.Count);
    }

    internal static ulong[] Select(IndexPostingSet[] sets, bool all, ulong[] uncovered, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = new ulong[uncovered.Length];
        if (!all)
        {
            foreach (var set in sets) set.UnionInto(result, token);
        }
        else
        {
            Array.Sort(sets, static (a, b) => a.Count.CompareTo(b.Count));
            var first = sets[0];
            if (first.Count != 0)
            {
                if (sets.Length == 1) first.UnionInto(result, token);
                else if (first.ordinals is { } sparse)
                {
                    // Only this query owns the copy. All other sets remain
                    // immutable, and writes never pass the read frontier.
                    var active = (int[])sparse.Clone();
                    var count = active.Length;
                    for (var i = 1; i < sets.Length && count != 0; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!first.SameStorage(sets[i]))
                            count = sets[i].IntersectSparse(active, count, token);
                    }
                    Mark(active.AsSpan(0, count), result, token);
                }
                else
                {
                    // All sets are dense: the selection threshold is
                    // monotonic in cardinality for this fixed universe.
                    first.bitmap!.CopyTo(result, 0);
                    for (var i = 1; i < sets.Length; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (first.SameStorage(sets[i])) continue;
                        var other = sets[i].bitmap!;
                        ulong any = 0;
                        for (var j = 0; j < result.Length; j++)
                        {
                            if ((j & 255) == 0) token.ThrowIfCancellationRequested();
                            result[j] &= other[j];
                            any |= result[j];
                        }
                        if (any == 0) break;
                    }
                }
            }
        }
        for (var i = 0; i < result.Length; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            result[i] |= uncovered[i];
        }
        token.ThrowIfCancellationRequested();
        return result;
    }

    private void UnionInto(ulong[] result, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bitmap is { } bits)
        {
            for (var i = 0; i < result.Length; i++)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                result[i] |= bits[i];
            }
        }
        else Mark(ordinals, result, token);
    }

    private static void Mark(ReadOnlySpan<int> values, ulong[] result, CancellationToken token)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var ordinal = values[i];
            result[ordinal >> 6] |= 1UL << (ordinal & 63);
        }
    }

    private int IntersectSparse(int[] active, int count, CancellationToken token)
    {
        var write = 0;
        if (bitmap is { } bits)
        {
            for (var i = 0; i < count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var ordinal = active[i];
                if ((bits[ordinal >> 6] & (1UL << (ordinal & 63))) != 0) active[write++] = ordinal;
            }
            return write;
        }
        var other = ordinals!;
        if (other.Length == 0) return 0;
        var j = 0;
        if ((long)other.Length >= 8L * count)
        {
            // Monotonic binary searches for skewed lengths. On a miss,
            // the complement of the result is the next insertion point.
            for (var i = 0; i < count && j < other.Length; i++)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                var ordinal = active[i];
                var found = Array.BinarySearch(other, j, other.Length - j, ordinal);
                if (found >= 0) { active[write++] = ordinal; j = found + 1; }
                else j = ~found;
            }
        }
        else
        {
            var i = 0;
            var steps = 0;
            while (i < count && j < other.Length)
            {
                if ((steps++ & 4095) == 0) token.ThrowIfCancellationRequested();
                var left = active[i]; var right = other[j];
                if (left < right) i++;
                else if (left > right) j++;
                else { active[write++] = left; i++; j++; }
            }
        }
        return write;
    }
}
#endif
