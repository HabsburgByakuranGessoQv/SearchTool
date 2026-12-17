using System.Numerics;
using Search.Engine;

namespace Search.Application;

internal sealed record LegacyMergedEvidence(long Count, MatchOccurrence[] Occurrences);

internal static class LegacyMergedEvidenceReader
{
    // The returned words come only from the same confirmed shared snapshot as the positions.
    internal static async Task<LegacyMergedEvidence> ReadAsync(LegacyPositionUnion union, LegacySharedReplay source,
        int maximumEvidence, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(union); ArgumentNullException.ThrowIfNull(source);
        if (maximumEvidence is < 0 or > 10000) throw new ArgumentOutOfRangeException(nameof(maximumEvidence));
        union.RequireSource(source);
        var selected = new List<(long Offset, int Length, ulong Roots)>(Math.Min(maximumEvidence, 200));
        var count = union.Merge((offset, length, roots) =>
        {
            if (offset > source.CharacterCount - length) throw new InvalidDataException("匹配位置超出已确认的正文。");
            if (selected.Count < maximumEvidence) selected.Add((offset, length, roots));
        }, token);
        token.ThrowIfCancellationRequested();
        if (selected.Count == 0) return new(count, []);
        var results = new MatchOccurrence[selected.Count];
        var active = new List<(int Index, char[] Text)>();
        var buffer = new char[8192];
        try
        {
            await using var lease = await source.OpenVerifiedReaderAsync(token).ConfigureAwait(false);
            var reader = lease.Reader;
            long position = 0;
            var next = 0;
            var completed = 0;
            while (completed < selected.Count)
            {
                token.ThrowIfCancellationRequested();
                var read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (read == 0) throw new InvalidDataException("匹配位置超出已确认的正文。");
                var blockEnd = checked(position + read);
                while (next < selected.Count && selected[next].Offset < blockEnd)
                {
                    active.Add((next, new char[selected[next].Length]));
                    next++;
                }
                for (var index = active.Count - 1; index >= 0; index--)
                {
                    var item = active[index];
                    var hit = selected[item.Index];
                    var first = Math.Max(position, hit.Offset);
                    var end = Math.Min(blockEnd, checked(hit.Offset + hit.Length));
                    if (first < end)
                        buffer.AsSpan((int)(first - position), (int)(end - first))
                            .CopyTo(item.Text.AsSpan((int)(first - hit.Offset)));
                    if (end != hit.Offset + hit.Length) continue;
                    var roots = hit.Roots;
                    var indexes = new int[BitOperations.PopCount(roots)];
                    for (var root = 0; roots != 0; root++)
                    { indexes[root] = BitOperations.TrailingZeroCount(roots); roots &= roots - 1; }
                    results[item.Index] = new MatchOccurrence(hit.Offset, hit.Length, new string(item.Text)) { RuleIndexes = indexes };
                    Array.Clear(item.Text);
                    active.RemoveAt(index); completed++;
                }
                position = blockEnd;
            }
            await lease.ConfirmAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(count, results);
        }
        finally
        {
            Array.Clear(buffer);
            foreach (var item in active) Array.Clear(item.Text);
        }
    }
}
