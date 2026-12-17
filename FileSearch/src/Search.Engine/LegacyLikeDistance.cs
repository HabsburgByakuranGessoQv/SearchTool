namespace Search.Engine;

/// <summary>Bounded edit comparison for the observed 8.5 LIKE word samples.</summary>
internal static class LegacyLikeDistance
{
    internal static int MaximumEdits(int length, int profile)
    {
        if (length is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(length));
        var divisor = profile switch
        {
            0 => 8,
            1 => 6,
            2 => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        };
        return Math.Min(length, 1 + length / divisor);
    }

    internal static bool WithinLimit(ReadOnlySpan<char> pattern, ReadOnlySpan<char> candidate, int profile,
        bool matchCase, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var limit = MaximumEdits(pattern.Length, profile);
        if (candidate.IsEmpty || Math.Abs(pattern.Length - candidate.Length) > limit) return false;
        return WithinLimit(pattern, candidate, limit, matchCase, cancellationToken,
            new int[pattern.Length + 1], new int[pattern.Length + 1], new int[pattern.Length + 1]);
    }

    internal static bool WithinLimit(ReadOnlySpan<char> pattern, ReadOnlySpan<char> candidate, int limit,
        bool matchCase, CancellationToken cancellationToken, int[] previousPrevious, int[] previous, int[] current)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (candidate.IsEmpty || Math.Abs(pattern.Length - candidate.Length) > limit) return false;
        if (pattern.Length == candidate.Length)
        {
            var substitutions = 0;
            for (var index = 0; index < pattern.Length; index++)
            {
                if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (Equal(pattern[index], candidate[index])) continue;
                if (++substitutions > limit) break;
            }
            if (substitutions <= limit) return true;
        }
        var unreachable = limit + 1;
        for (var i = 0; i <= Math.Min(limit, pattern.Length); i++) previous[i] = i;
        // The first row reads at most one cell beyond the initialized prefix.
        if (limit < pattern.Length) previous[limit + 1] = unreachable;

        var previousMinimum = 0;
        for (var row = 1; row <= candidate.Length; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = Math.Max(1, row - limit);
            var last = Math.Min(pattern.Length, row + limit);
            // Only the active band and its immediate neighbours can be read by later rows.
            current[first - 1] = first == 1 && row <= limit ? row : unreachable;
            if (last < pattern.Length) current[last + 1] = unreachable;
            var rowMinimum = current[first - 1];
            for (var column = first; column <= last; column++)
            {
                if ((column & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var value = Math.Min(Math.Min(previous[column] + 1, current[column - 1] + 1),
                    previous[column - 1] + (Equal(pattern[column - 1], candidate[row - 1]) ? 0 : 1));
                // The observed reference accepts internal swaps but does not treat a leading swap as one edit.
                if (row > 2 && column > 2 && Equal(pattern[column - 1], candidate[row - 2]) &&
                    Equal(pattern[column - 2], candidate[row - 1]))
                    value = Math.Min(value, previousPrevious[column - 2] + 1);
                current[column] = Math.Min(value, unreachable);
                rowMinimum = Math.Min(rowMinimum, current[column]);
            }
            // A swap can skip one row, so both preceding frontiers must be unreachable.
            if (rowMinimum > limit && previousMinimum > limit) return false;
            previousMinimum = rowMinimum;
            (previousPrevious, previous, current) = (previous, current, previousPrevious);
        }
        return previous[pattern.Length] <= limit;

        bool Equal(char left, char right) => matchCase ? left == right :
            ReferenceCase.FoldCodeUnit(left) == ReferenceCase.FoldCodeUnit(right);
    }
}
