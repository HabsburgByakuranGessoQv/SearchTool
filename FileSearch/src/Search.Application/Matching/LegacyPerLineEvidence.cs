using Search.Contracts;
using Search.Engine;

namespace Search.Application;

// Input batches must describe the same complete body line, with one rule per
// original word-list row. Results remain provisional until the source is verified.
internal static class LegacyPerLineEvidence
{
    internal static bool TryMerge(IReadOnlyList<MatchEvaluation> batches, bool requireAll, long lineOffset, int lineLength,
        int maximumPositions, out MatchDecision decision, out MatchOccurrence[] occurrences, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(batches);
        if (lineOffset < 0 || lineLength < 0 || maximumPositions < 1) throw new ArgumentOutOfRangeException();
        decision = MatchDecision.Undetermined;
        occurrences = [];
        var totalRows = 0;
        foreach (var batch in batches)
        {
            token.ThrowIfCancellationRequested();
            if (batch is null || batch.Rules is null || batch.Rules.Count is < 1 or > 64 ||
                batch.Rules.Count > LegacyRowCounting.MaximumRows - totalRows)
                throw new ArgumentException("词表行匹配批次无效。");
            totalRows += batch.Rules.Count;
        }
        if (totalRows == 0) throw new ArgumentException("词表行匹配批次不能为空。");
        var rows = new MatchDecision[totalRows];
        var rowStart = 0;
        foreach (var batch in batches)
        {
            token.ThrowIfCancellationRequested();
            if (!batch.CountComplete || batch.Rules.Any(row => row is null || !row.CountComplete) ||
                batch.Occurrences is null || batch.Count != batch.Occurrences.Count) return false;
            foreach (var row in batch.Rules) rows[rowStart++] = row.Decision;
        }
        var contributing = new bool[totalRows];
        var combined = LegacyPerLineDecision.Combine(rows, requireAll, contributing, out var complete);
        if (!complete) return false;
        var positions = new SortedDictionary<(long Offset, int Length), (string Word, HashSet<int> Rows)>();
        rowStart = 0;
        foreach (var batch in batches)
        {
            token.ThrowIfCancellationRequested();
            foreach (var hit in batch.Occurrences)
            {
                token.ThrowIfCancellationRequested();
                if (hit is null || hit.Offset < 0 || hit.Length < 1 || hit.Length > lineLength || hit.Offset > lineLength - hit.Length || hit.Offset > long.MaxValue - lineOffset ||
                    hit.Offset + lineOffset > long.MaxValue - hit.Length || hit.Word is null || hit.Word.Length != hit.Length ||
                    hit.RuleIndexes is not { Length: > 0 } || hit.RuleIndexes.Any(index => index < 0 || index >= batch.Rules.Count))
                    throw new InvalidDataException("词表行匹配位置无效。");
                var key = (lineOffset + hit.Offset, hit.Length);
                HashSet<int>? eligible = null;
                foreach (var index in hit.RuleIndexes)
                {
                    var row = rowStart + index;
                    if (!contributing[row]) continue;
                    if (eligible is null)
                    {
                        if (positions.TryGetValue(key, out var previous))
                        {
                            if (!string.Equals(previous.Word, hit.Word, StringComparison.Ordinal))
                                throw new InvalidDataException("同一位置的匹配内容不一致。");
                            eligible = previous.Rows;
                        }
                        else
                        {
                            if (positions.Count == maximumPositions) return false;
                            eligible = [];
                            positions.Add(key, (hit.Word, eligible));
                        }
                    }
                    eligible.Add(row);
                }
            }
            rowStart += batch.Rules.Count;
        }
        var completedOccurrences = positions.Select(item => new MatchOccurrence(item.Key.Offset, item.Key.Length, item.Value.Word)
            { RuleIndexes = item.Value.Rows.Order().ToArray() }).ToArray();
        token.ThrowIfCancellationRequested();
        decision = combined;
        occurrences = completedOccurrences;
        return true;
    }
}
