using Search.Engine;

namespace Search.Application;

/// <summary>
/// Builds a bounded union of body positions belonging to confirmed matching rows.
/// The caller must evaluate every batch against the same immutable content snapshot.
/// This component deliberately does not infer completeness from a bounded evidence list.
/// </summary>
internal sealed class LegacyMatchedRowEvidence
{
    private readonly int maximumPositions;
    private readonly int expectedBatches;
    private readonly HashSet<(long Offset, int Length)> positions = [];
    private int batches;
    private bool unavailable;

    internal LegacyMatchedRowEvidence(int expectedBatches, int maximumPositions)
    {
        if (expectedBatches < 1) throw new ArgumentOutOfRangeException(nameof(expectedBatches));
        if (maximumPositions < 1) throw new ArgumentOutOfRangeException(nameof(maximumPositions));
        this.expectedBatches = expectedBatches;
        this.maximumPositions = maximumPositions;
    }

    /// <summary>
    /// Adds a complete batch or makes the result unavailable. An incomplete scan, an
    /// undecided row, or truncated evidence cannot produce a complete row count.
    /// Batches are consumed in order and must be supplied exactly once.
    /// </summary>
    internal void AddBatch(int batchIndex, MatchEvaluation evaluation)
    {
        ArgumentNullException.ThrowIfNull(evaluation);
        if (batchIndex != batches || batches >= expectedBatches)
            throw new InvalidOperationException("旧词表批次顺序无效。");
        batches++;
        if (unavailable) return;
        if (!evaluation.CountComplete || evaluation.Rules.Count == 0 ||
            evaluation.Rules.Any(row => row.Decision == MatchDecision.Undetermined || !row.CountComplete) ||
            evaluation.Count != evaluation.Occurrences.Count)
        {
            Invalidate();
            return;
        }

        foreach (var hit in evaluation.Occurrences)
        {
            if (hit.Offset < 0 || hit.Length <= 0 || hit.Offset > long.MaxValue - hit.Length || hit.RuleIndexes.Length == 0 ||
                hit.RuleIndexes.Any(index => index < 0 || index >= evaluation.Rules.Count))
            {
                Invalidate();
                return;
            }
            if (!hit.RuleIndexes.Any(index => evaluation.Rules[index].Decision == MatchDecision.Matched))
                continue;
            if (positions.Add((hit.Offset, hit.Length)) && positions.Count > maximumPositions)
            {
                Invalidate();
                return;
            }
        }
    }

    internal bool TryGetCount(out long count)
    {
        count = 0;
        if (unavailable || batches != expectedBatches) return false;
        count = positions.Count;
        return true;
    }

    private void Invalidate()
    {
        unavailable = true;
        positions.Clear();
    }
}
