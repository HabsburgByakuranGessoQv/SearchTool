using Search.Contracts;
using Search.Engine;

namespace Search.Application;

// Decisions here describe one body line only. The caller retains the separate
// source-row and occurrence identities until the whole line is confirmed.
internal static class LegacyPerLineDecision
{
    internal static MatchDecision Combine(ReadOnlySpan<MatchDecision> rows, bool requireAll, Span<bool> contributes, out bool complete)
    {
        if (rows.Length is < 1 or > LegacyRowCounting.MaximumRows || contributes.Length != rows.Length)
            throw new ArgumentException("词表行判断结果无效。");
        var state = new DecisionState();
        for (var index = 0; index < rows.Length; index++)
            state.Add(rows[index]);
        var group = state.Result(requireAll, out complete);
        for (var index = 0; index < rows.Length; index++)
            contributes[index] = group == MatchDecision.Matched && rows[index] == MatchDecision.Matched;
        return group;
    }

    internal static MatchDecision CombineBatches(IReadOnlyList<MatchEvaluation> batches, bool requireAll, out bool complete)
    {
        ArgumentNullException.ThrowIfNull(batches);
        var state = new DecisionState();
        var count = 0;
        for (var index = 0; index < batches.Count; index++)
        {
            var batch = batches[index];
            if (batch?.Rules is null || batch.Rules.Count is < 1 or > 64 ||
                batch.Rules.Count > LegacyRowCounting.MaximumRows - count)
                throw new ArgumentException("词表行判断结果无效。");
            count += batch.Rules.Count;
            for (var row = 0; row < batch.Rules.Count; row++)
                state.Add(batch.Rules[row]?.Decision ?? throw new ArgumentException("词表行判断结果无效。"));
        }
        if (count == 0) throw new ArgumentException("词表行判断结果无效。");
        return state.Result(requireAll, out complete);
    }

    private struct DecisionState
    {
        private bool matched, notMatched, unknown;
        internal void Add(MatchDecision value)
        {
            switch (value)
            {
                case MatchDecision.Matched: matched = true; break;
                case MatchDecision.NotMatched: notMatched = true; break;
                case MatchDecision.Undetermined: unknown = true; break;
                default: throw new ArgumentException("词表行判断结果无效。");
            }
        }
        internal readonly MatchDecision Result(bool requireAll, out bool complete)
        {
            complete = !unknown;
            return requireAll ? notMatched ? MatchDecision.NotMatched : unknown ? MatchDecision.Undetermined : MatchDecision.Matched
                : matched ? MatchDecision.Matched : unknown ? MatchDecision.Undetermined : MatchDecision.NotMatched;
        }
    }
}
