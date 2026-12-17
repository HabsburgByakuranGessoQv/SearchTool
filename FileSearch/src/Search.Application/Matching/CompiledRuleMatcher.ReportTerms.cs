using Search.Engine;

namespace Search.Application;

internal sealed partial class CompiledRuleMatcher
{
    // Reporting attribution is opt-in and does not alter the ordinary matcher.
    internal async Task<MatchEvaluation> StreamTermEvidenceAsync(TextReader reader, RuleMatchContext context,
        Action<long, int, ulong, string, int> observePosition,
        Action<long, int, ConfiguredMatchTerm, ulong, string, int> observeTerm,
        Func<bool> complete, Func<long, int, bool>? allowed, CancellationToken token, TextLineBreaks lineBreaks = default,
        Action? reset = null, Action<ReadOnlyMemory<char>>? replaySource = null,
        Func<bool>? capturedSnapshotComplete = null, Action? confirmedPartialRows = null,
        Func<long?>? confirmedClosedLineRevision = null)
    {
        ArgumentNullException.ThrowIfNull(reader); ArgumentNullException.ThrowIfNull(observePosition);
        ArgumentNullException.ThrowIfNull(observeTerm); ArgumentNullException.ThrowIfNull(complete);
        token.ThrowIfCancellationRequested();
        if (!NeedsBody(context)) return EvaluateEmpty(context, explain: true);
        void Position(long offset, int length, ulong roots, string block, int start)
        {
            token.ThrowIfCancellationRequested();
            observePosition(offset, length, Map(roots), block, start);
        }
        void Term(long offset, int length, ConfiguredMatchTerm term, ulong roots, string block, int start)
        {
            token.ThrowIfCancellationRequested();
            observeTerm(offset, length, term, Map(roots), block, start);
        }
        var partialLineProof = CanUseSpreadsheetLinePartial(context)
            ? confirmedClosedLineRevision : null;
        var partialLineConfirmed = false;
        void ConfirmedPartial()
        {
            if (partialLineProof is not null) partialLineConfirmed = true;
            confirmedPartialRows?.Invoke();
        }
        var evaluation = legacy?.Applies(context.BodyRoots) == true
            ? await legacy.StreamTermEvidenceAsync(reader, Position, Term, complete, allowed, context.Metadata,
                context.BodyRoots, lineBreaks, token, reset, replaySource, capturedSnapshotComplete, ConfirmedPartial, partialLineProof).ConfigureAwait(false)
            : await body!.EvaluateTermEvidenceAsync(reader, Position, Term, token, complete, allowed, context.Metadata,
                context.BodyRoots, lineBreaks).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Finish(evaluation, context, explain: !partialLineConfirmed);

        ulong Map(ulong roots)
        {
            if (identity) return roots;
            ulong mapped = 0;
            while (roots != 0)
            {
                var index = System.Numerics.BitOperations.TrailingZeroCount(roots);
                mapped |= 1UL << bodyToRoot[index]; roots &= roots - 1;
            }
            return mapped;
        }
    }
}

