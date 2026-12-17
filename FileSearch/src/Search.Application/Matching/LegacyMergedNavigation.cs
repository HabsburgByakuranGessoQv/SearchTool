using System.Numerics;
using Search.Engine;

namespace Search.Application;

internal sealed record LegacyMergedNavigation(long Count, long EligibleCount, MatchOccurrence[] Page,
    bool HasPrevious, bool HasNext, NavigationContext[] Contexts, long? FirstOrdinal);

internal static class LegacyMergedNavigationReader
{
    private readonly record struct Candidate(long Offset, int Length, ulong Roots, long Ordinal);
    private sealed record ContextBuffer(Candidate Hit, long ReadStart, long Start, long End, char[] Text);

    internal static async Task<LegacyMergedNavigation> ReadAsync(LegacyPositionUnion union, LegacySharedReplay source,
        NavigationWindow window, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(union); ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(window);
        ValidateWindow(window, union.AllowedRoots);
        union.RequireSource(source);
        var included = window.IncludedRoots & union.AllowedRoots;
        var retained = new Queue<Candidate>(window.PageSize);
        long eligible = 0;
        var count = union.Merge((offset, length, roots) =>
        {
            if (offset > source.CharacterCount - length) throw new InvalidDataException("匹配位置超出已确认的正文。");
            if ((roots & included) == 0) return;
            var ordinal = eligible; eligible = checked(eligible + 1);
            if (window.Cursor is { } boundary)
            {
                var compare = Compare(offset, length, boundary.Offset, boundary.Length);
                if (window.Backward ? compare >= 0 : compare <= 0) return;
            }
            if (retained.Count == window.PageSize)
            {
                if (!window.Backward) return;
                retained.Dequeue();
            }
            retained.Enqueue(new(offset, length, roots, ordinal));
        }, token);
        var candidates = retained.ToArray();
        var selected = new List<Candidate>(candidates.Length);
        var characters = 0;
        if (window.Backward)
        {
            for (var index = candidates.Length - 1; index >= 0; index--) if (!Take(candidates[index])) break;
            selected.Reverse();
        }
        else foreach (var candidate in candidates) if (!Take(candidate)) break;
        var page = new MatchOccurrence[selected.Count];
        var contexts = new NavigationContext[selected.Count];
        var pending = new List<ContextBuffer>(selected.Count);
        var buffer = new char[8192];
        try
        {
            foreach (var hit in selected)
            {
                var start = Math.Max(0, hit.Offset - 400);
                var end = Math.Min(source.CharacterCount, checked(hit.Offset + hit.Length + 400));
                var readStart = Math.Max(0, start - 1);
                var readEnd = Math.Min(source.CharacterCount, end + 1);
                pending.Add(new(hit, readStart, start, end, new char[checked((int)(readEnd - readStart))]));
            }
            if (pending.Count > 0)
            {
                await using var lease = await source.OpenVerifiedReaderAsync(token).ConfigureAwait(false);
                var reader = lease.Reader;
                var last = pending.Max(item => item.ReadStart + item.Text.Length);
                long position = 0;
                while (position < last)
                {
                    token.ThrowIfCancellationRequested();
                    var read = await reader.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, last - position)), token).ConfigureAwait(false);
                    if (read == 0) throw new InvalidDataException("匹配正文上下文不完整。");
                    var blockEnd = checked(position + read);
                    foreach (var item in pending)
                    {
                        var first = Math.Max(position, item.ReadStart);
                        var end = Math.Min(blockEnd, item.ReadStart + item.Text.Length);
                        if (first < end) buffer.AsSpan((int)(first - position), (int)(end - first))
                            .CopyTo(item.Text.AsSpan((int)(first - item.ReadStart)));
                    }
                    position = blockEnd;
                }
                await lease.ConfirmAsync(token).ConfigureAwait(false);
                for (var index = 0; index < pending.Count; index++)
                {
                    var item = pending[index]; var start = item.Start; var end = item.End;
                    char At(long offset) => item.Text[checked((int)(offset - item.ReadStart))];
                    if (start > 0 && char.IsLowSurrogate(At(start)) && char.IsHighSurrogate(At(start - 1))) start--;
                    if (end < source.CharacterCount && end > 0 && char.IsHighSurrogate(At(end - 1)) && char.IsLowSurrogate(At(end))) end++;
                    if (start == 0 && char.IsLowSurrogate(At(start)) && start < item.Hit.Offset) start++;
                    if (end == source.CharacterCount && char.IsHighSurrogate(At(end - 1)) && end > item.Hit.Offset + item.Hit.Length) end--;
                    var roots = item.Hit.Roots;
                    var indexes = new int[BitOperations.PopCount(roots)];
                    for (var root = 0; roots != 0; root++) { indexes[root] = BitOperations.TrailingZeroCount(roots); roots &= roots - 1; }
                    page[index] = new(item.Hit.Offset, item.Hit.Length,
                        new string(item.Text, checked((int)(item.Hit.Offset - item.ReadStart)), item.Hit.Length)) { RuleIndexes = indexes };
                    contexts[index] = new(start, new string(item.Text, checked((int)(start - item.ReadStart)), checked((int)(end - start))));
                }
            }
            token.ThrowIfCancellationRequested();
            return new(count, eligible, page, selected.Count > 0 && selected[0].Ordinal > 0,
                selected.Count > 0 && selected[^1].Ordinal + 1 < eligible, contexts,
                selected.Count == 0 ? null : selected[0].Ordinal + 1);
        }
        finally
        {
            Array.Clear(buffer);
            foreach (var item in pending) Array.Clear(item.Text);
        }

        bool Take(Candidate item)
        {
            if (item.Length > window.MaxWordCharacters - characters)
            {
                if (selected.Count == 0) throw new InvalidDataException("单个匹配位置过大，无法显示。");
                return false;
            }
            characters += item.Length; selected.Add(item); return true;
        }
    }

    internal static void ValidateWindow(NavigationWindow window, ulong allowedRoots)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.PageSize is < 1 or > 32 || window.MaxWordCharacters is < 4096 or > 32768 ||
            window.IncludedRoots != ulong.MaxValue && (window.IncludedRoots & ~allowedRoots) != 0 ||
            window.Cursor is { } cursor && (cursor.Offset < 0 || cursor.Length <= 0 || cursor.Offset > long.MaxValue - cursor.Length))
            throw new ArgumentException("位置范围无效，请重新选择。", nameof(window));
    }

    private static int Compare(long leftOffset, int leftLength, long rightOffset, int rightLength)
    {
        var offset = leftOffset.CompareTo(rightOffset);
        return offset != 0 ? offset : leftLength.CompareTo(rightLength);
    }
}
