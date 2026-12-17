using Search.Engine;

namespace Search.Application;

internal static class LegacyMergedTermReport
{
    // Position and term callbacks remain provisional until the whole join succeeds.
    internal static async Task<long> StreamAsync(LegacyPositionUnion positions, LegacyTermSpool terms,
        LegacyReportTermSlots slots, LegacySharedReplay source,
        Action<long, int, ulong, string, int> observePosition,
        Action<long, int, ConfiguredMatchTerm, ulong, string, int> observeTerm, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(positions); ArgumentNullException.ThrowIfNull(terms);
        ArgumentNullException.ThrowIfNull(slots); ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(observePosition); ArgumentNullException.ThrowIfNull(observeTerm);
        using var ordered = terms.ReadSorted(source, token).GetEnumerator();
        var hasTerm = ordered.MoveNext();
        var count = await LegacyMergedReportEvidence.StreamAsync(positions, source, (offset, length, roots, block, start) =>
        {
            token.ThrowIfCancellationRequested();
            if (!hasTerm || ordered.Current.Offset != offset || ordered.Current.Length != length)
                throw new InvalidDataException("关键词与匹配位置无法对应。");
            observePosition(offset, length, roots, block, start);
            ulong termRoots = 0;
            while (hasTerm && ordered.Current.Offset == offset && ordered.Current.Length == length)
            {
                var term = ordered.Current;
                if ((term.Roots & ~roots) != 0) throw new InvalidDataException("关键词规则归属无法确认。");
                termRoots |= term.Roots;
                observeTerm(offset, length, slots.Get(term.Slot), term.Roots, block, start);
                hasTerm = ordered.MoveNext();
            }
            if (termRoots != roots) throw new InvalidDataException("关键词规则归属不完整。");
        }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (hasTerm) throw new InvalidDataException("关键词与匹配位置无法对应。");
        return count;
    }
}
