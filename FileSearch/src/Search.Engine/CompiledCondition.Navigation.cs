using System.Numerics;

namespace Search.Engine;

/// <summary>A strict cursor over the original UTF-16 body; equal offsets with different lengths are distinct.</summary>
public readonly record struct NavigationCursor(long Offset, int Length);

/// <summary>Rule roots select which evidence groups appear, without changing matching or attribution.</summary>
public sealed record NavigationWindow(NavigationCursor? Cursor, bool Backward, int PageSize = 32,
    int MaxWordCharacters = 32768, ulong IncludedRoots = ulong.MaxValue);

/// <summary>Original UTF-16 offset and a bounded excerpt from the same matching read.</summary>
public sealed record NavigationContext(long Offset, string Text);

/// <summary>
/// Page flags and EligibleCount describe only positive positions observed in the supplied reader.
/// For an empty page both flags are false. Before treating a boundary as the real end, reporting a
/// complete count, or wrapping automatically, callers must first require Evaluation.CountComplete;
/// it can be false even when complete was requested (for example malformed UTF-16 in fuzzy scanning).
/// Even with complete coverage, callers must separately verify the expected source identity.
/// </summary>
public sealed record NavigationEvaluation(MatchEvaluation Evaluation, IReadOnlyList<MatchOccurrence> Page,
    long EligibleCount, bool HasPrevious, bool HasNext)
{
    // Each context corresponds to the page entry at the same index; a block edge can shorten it.
    public IReadOnlyList<NavigationContext> Contexts { get; init; } = [];
    internal long? FirstOrdinal { get; init; }
    internal long EvidenceEligibleCount { get; init; }
}

public sealed partial class CompiledCondition
{
    /// <summary>Evaluate the supplied reader while retaining a bounded page of observed positive body evidence.</summary>
    public Task<NavigationEvaluation> EvaluateNavigationAsync(TextReader reader, NavigationWindow window,
        bool complete = true, int maxEvidence = 0, CancellationToken cancellationToken = default,
        Func<bool>? completionProvider = null, Func<long, int, bool>? occurrenceAllowed = null,
        bool explain = false, MetadataText? metadata = null, ulong activeRoots = ulong.MaxValue, TextLineBreaks lineBreaks = default)
        => EvaluateNavigationCoreAsync(reader, window, complete, maxEvidence, cancellationToken, completionProvider,
            occurrenceAllowed, explain, metadata, activeRoots, lineBreaks, ulong.MaxValue);

    internal Task<NavigationEvaluation> EvaluateNavigationWithEvidenceRootsAsync(TextReader reader, NavigationWindow window,
        bool complete, int maxEvidence, CancellationToken cancellationToken, Func<bool>? completionProvider,
        Func<long, int, bool>? occurrenceAllowed, bool explain, MetadataText? metadata, ulong activeRoots,
        TextLineBreaks lineBreaks, ulong evidenceRoots) =>
        EvaluateNavigationCoreAsync(reader, window, complete, maxEvidence, cancellationToken, completionProvider,
            occurrenceAllowed, explain, metadata, activeRoots, lineBreaks, evidenceRoots);

    // Evidence is provisional until the caller checks the returned evaluation and source identity.
    // The block is valid only during the callback and must not be retained by reference.
    internal async Task<MatchEvaluation> EvaluateEvidenceStreamAsync(TextReader reader,
        Action<long, int, ulong, string, int> observe, CancellationToken cancellationToken,
        Func<bool>? completionProvider = null, Func<long, int, bool>? occurrenceAllowed = null,
        MetadataText? metadata = null, ulong activeRoots = ulong.MaxValue, TextLineBreaks lineBreaks = default)
    {
        ArgumentNullException.ThrowIfNull(observe);
        var result = await EvaluateNavigationCoreAsync(reader, new(null, false, 1), true, 0, cancellationToken,
            completionProvider, occurrenceAllowed, true, metadata, activeRoots, lineBreaks, ulong.MaxValue, observe).ConfigureAwait(false);
        return result.Evaluation;
    }

    // The line and its selected roots were independently confirmed before streaming.
    internal async Task<MatchEvaluation> EvaluateIsolatedLineEvidenceAsync(TextReader reader, long lineNumber,
        ulong activeRoots, Action<long, int, ulong, string, int> observe, Func<long, int, bool>? occurrenceAllowed,
        TextLineBreaks lineBreaks, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observe);
        if (lineNumber < 1) throw new ArgumentOutOfRangeException(nameof(lineNumber));
        if (lineByLineRoots != 0 || UsesMetadata) throw new InvalidOperationException("单行匹配条件无效。");
        var result = await EvaluateNavigationCoreAsync(reader, new(null, false, 1), true, 0, cancellationToken,
            null, occurrenceAllowed, true, null, activeRoots, lineBreaks, ulong.MaxValue, observe,
            initialLine: lineNumber, isolatedLine: true).ConfigureAwait(false);
        return result.Evaluation;
    }

    private async Task<NavigationEvaluation> EvaluateNavigationCoreAsync(TextReader reader, NavigationWindow window,
        bool complete, int maxEvidence, CancellationToken cancellationToken, Func<bool>? completionProvider,
        Func<long, int, bool>? occurrenceAllowed, bool explain, MetadataText? metadata, ulong activeRoots,
        TextLineBreaks lineBreaks, ulong evidenceRoots, Action<long, int, ulong, string, int>? observe = null,
        long initialLine = 1, bool isolatedLine = false)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.PageSize is < 1 or > 32 || window.MaxWordCharacters is < 4096 or > 32768 ||
            window.Cursor is { } cursor && (cursor.Offset < 0 || cursor.Length <= 0 || cursor.Offset > long.MaxValue - cursor.Length))
            throw new ArgumentException("位置范围无效，请重新选择。", nameof(window));
        var validRoots = roots.Length == 64 ? ulong.MaxValue : (1UL << roots.Length) - 1;
        if (window.IncludedRoots != ulong.MaxValue && (window.IncludedRoots & ~validRoots) != 0)
            throw new ArgumentException("规则位置范围无效，请重新选择。", nameof(window));
        var collector = new NavigationCollector(window with { IncludedRoots = window.IncludedRoots & validRoots }, evidenceRoots & validRoots, observe);
        var evaluation = await EvaluateCoreAsync(reader, complete, maxEvidence, cancellationToken, completionProvider,
            occurrenceAllowed, explain, metadata, activeRoots, null, collector, lineBreaks: lineBreaks, evidenceRoots: evidenceRoots,
            initialLine: initialLine, isolatedLine: isolatedLine).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return collector.Finish(evaluation);
    }

    private sealed class NavigationCollector(NavigationWindow window, ulong evidenceRoots, Action<long, int, ulong, string, int>? observe)
    {
        private readonly Queue<Candidate> retained = new(window.PageSize);
        private NavigationCursor? previous;
        private long eligibleCount;
        private long evidenceEligibleCount;

        // Each candidate keeps a reference to an existing bounded matching block; text and root arrays
        // are copied only for the final page. No memory grows with the number of matches.
        private readonly record struct Candidate(NavigationCursor Cursor, ulong Roots, string Block, int Start, long Ordinal);

        internal void Observe(long offset, int length, ulong roots, string block, int start)
        {
            if ((roots & evidenceRoots) != 0) evidenceEligibleCount = checked(evidenceEligibleCount + 1);
            if ((roots & window.IncludedRoots) == 0) return;
            if (offset < 0 || length <= 0 || start < 0 || start > block.Length - length)
                throw new InvalidDataException("匹配位置无法确认。");
            var cursor = new NavigationCursor(offset, length);
            if (previous is { } prior && Compare(cursor, prior) <= 0)
                throw new InvalidDataException("匹配位置顺序无法确认。");
            previous = cursor;
            var ordinal = eligibleCount;
            eligibleCount = checked(eligibleCount + 1);
            if (observe is not null)
            {
                observe(offset, length, roots & window.IncludedRoots, block, start);
                return;
            }
            if (window.Cursor is { } boundary && (window.Backward ? Compare(cursor, boundary) >= 0 : Compare(cursor, boundary) <= 0))
                return;
            if (!window.Backward && retained.Count == window.PageSize) return;
            if (window.Backward && retained.Count == window.PageSize) retained.Dequeue();
            retained.Enqueue(new(cursor, roots, block, start, ordinal));
        }

        internal NavigationEvaluation Finish(MatchEvaluation evaluation)
        {
            var candidates = retained.ToArray();
            var selected = new List<Candidate>(candidates.Length);
            var characters = 0;
            if (!window.Backward)
            {
                foreach (var item in candidates) if (!Take(item)) break;
            }
            else
            {
                for (var i = candidates.Length - 1; i >= 0; i--) if (!Take(candidates[i])) break;
                selected.Reverse();
            }
            var page = selected.Select(item => new MatchOccurrence(item.Cursor.Offset, item.Cursor.Length,
                item.Block.Substring(item.Start, item.Cursor.Length)) { RuleIndexes = RootIndexes(item.Roots) }).ToArray();
            return new(evaluation, page, eligibleCount, selected.Count > 0 && selected[0].Ordinal > 0,
                selected.Count > 0 && selected[^1].Ordinal + 1 < eligibleCount)
            {
                Contexts = selected.Select(Context).ToArray(), EvidenceEligibleCount = evidenceEligibleCount,
                FirstOrdinal = selected.Count == 0 ? null : selected[0].Ordinal + 1
            };

            bool Take(Candidate item)
            {
                if (item.Cursor.Length > window.MaxWordCharacters - characters)
                {
                    if (selected.Count == 0) throw new InvalidDataException("单个匹配位置过大，无法显示。");
                    return false;
                }
                characters += item.Cursor.Length;
                selected.Add(item);
                return true;
            }
        }

        private static NavigationContext Context(Candidate item)
        {
            var start = Math.Max(0, item.Start - 400);
            var end = Math.Min(item.Block.Length, item.Start + item.Cursor.Length + 400);
            if (start > 0 && char.IsLowSurrogate(item.Block[start]) && char.IsHighSurrogate(item.Block[start - 1])) start--;
            if (end < item.Block.Length && end > 0 && char.IsHighSurrogate(item.Block[end - 1]) && char.IsLowSurrogate(item.Block[end])) end++;
            // A reader block can split a valid surrogate pair; omit the unpaired context half.
            if (start == 0 && char.IsLowSurrogate(item.Block[start]) && start < item.Start) start++;
            if (end == item.Block.Length && char.IsHighSurrogate(item.Block[end - 1]) && end > item.Start + item.Cursor.Length) end--;
            return new(item.Cursor.Offset - item.Start + start, item.Block.Substring(start, end - start));
        }

        private static int Compare(NavigationCursor left, NavigationCursor right)
        {
            var offset = left.Offset.CompareTo(right.Offset);
            return offset != 0 ? offset : left.Length.CompareTo(right.Length);
        }

        private static int[] RootIndexes(ulong roots)
        {
            var indexes = new int[BitOperations.PopCount(roots)];
            for (var index = 0; roots != 0; index++)
            {
                indexes[index] = BitOperations.TrailingZeroCount(roots);
                roots &= roots - 1;
            }
            return indexes;
        }
    }
}
