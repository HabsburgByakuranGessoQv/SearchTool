using Search.Contracts;
using Search.Engine;
using System.Numerics;

namespace Search.Application;

internal sealed record LegacyMixedLinePlan(int BodyIndex, LegacyRowBatchMatcher Matcher, bool RequireAll, ContentLineRange? Range);

internal static class LegacyMixedLineMatcher
{
    // The caller keeps the shared snapshot alive and treats a null result as unconfirmed.
    internal static async Task<MatchEvaluation?> EvaluateAsync(LegacySharedReplay source, CompiledCondition original,
        IReadOnlyList<LegacyMixedLinePlan> plans, int rootCount, ulong activeRoots, bool requireAll, int maximumEvidence,
        bool explain, MetadataText? metadata, Func<long, int, bool>? occurrenceAllowed, TextLineBreaks lineBreaks,
        Func<TextReader, Action<long, int, ulong, string, int>, ulong, CancellationToken, Task<MatchEvaluation>>? ordinary,
        CancellationToken token, Func<Stream>? openPositions = null, Func<LegacyEncryptedSnapshot>? openLineSnapshot = null)
        => (await RunAsync(source, original, plans, rootCount, activeRoots, requireAll, maximumEvidence, explain,
            metadata, occurrenceAllowed, lineBreaks, ordinary, null, null, null, null, token, openPositions, openLineSnapshot).ConfigureAwait(false)).Evaluation;

    // Report callbacks are provisional until a non-null evaluation is returned.
    internal static async Task<MatchEvaluation?> StreamEvidenceAsync(LegacySharedReplay source, CompiledCondition original,
        IReadOnlyList<LegacyMixedLinePlan> plans, int rootCount, ulong activeRoots, bool requireAll,
        MetadataText? metadata, Func<long, int, bool>? occurrenceAllowed, TextLineBreaks lineBreaks,
        Func<TextReader, Action<long, int, ulong, string, int>, ulong, CancellationToken, Task<MatchEvaluation>>? ordinary,
        Action<long, int, ulong, string, int> observe, CancellationToken token,
        Func<Stream>? openPositions = null, Func<LegacyEncryptedSnapshot>? openLineSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(observe);
        return (await RunAsync(source, original, plans, rootCount, activeRoots, requireAll, 0, true,
            metadata, occurrenceAllowed, lineBreaks, ordinary, null, observe, null, null, token, openPositions, openLineSnapshot).ConfigureAwait(false)).Evaluation;
    }

    internal static async Task<MatchEvaluation?> StreamTermEvidenceAsync(LegacySharedReplay source, CompiledCondition original,
        IReadOnlyList<LegacyMixedLinePlan> plans, int rootCount, ulong activeRoots, bool requireAll,
        MetadataText? metadata, Func<long, int, bool>? occurrenceAllowed, TextLineBreaks lineBreaks,
        Func<TextReader, Action<long, int, ulong, string, int>, ulong, CancellationToken, Task<MatchEvaluation>>? ordinary,
        Func<TextReader, Action<long, int, ulong, string, int>, Action<long, int, ConfiguredMatchTerm, ulong, string, int>, ulong, CancellationToken, Task<MatchEvaluation>>? ordinaryTerms,
        Action<long, int, ulong, string, int> observePosition,
        Action<long, int, ConfiguredMatchTerm, ulong, string, int> observeTerm, CancellationToken token,
        Func<Stream>? openPositions = null, Func<LegacyEncryptedSnapshot>? openLineSnapshot = null,
        int maximumEvidence = 0, bool explain = true, Func<long?>? confirmedClosedLineRevision = null)
    {
        ArgumentNullException.ThrowIfNull(observePosition); ArgumentNullException.ThrowIfNull(observeTerm);
        return (await RunAsync(source, original, plans, rootCount, activeRoots, requireAll, maximumEvidence, explain,
            metadata, occurrenceAllowed, lineBreaks, ordinary, null, observePosition, ordinaryTerms, observeTerm,
            token, openPositions, openLineSnapshot, confirmedClosedLineRevision).ConfigureAwait(false)).Evaluation;
    }

    internal static async Task<NavigationEvaluation?> NavigateAsync(LegacySharedReplay source, CompiledCondition original,
        IReadOnlyList<LegacyMixedLinePlan> plans, int rootCount, ulong activeRoots, bool requireAll, NavigationWindow window,
        MetadataText? metadata, Func<long, int, bool>? occurrenceAllowed, TextLineBreaks lineBreaks,
        Func<TextReader, Action<long, int, ulong, string, int>, ulong, CancellationToken, Task<MatchEvaluation>>? ordinary,
        CancellationToken token, Func<Stream>? openPositions = null, Func<LegacyEncryptedSnapshot>? openLineSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (rootCount is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(rootCount));
        LegacyMergedNavigationReader.ValidateWindow(window, rootCount == 64 ? ulong.MaxValue : (1UL << rootCount) - 1);
        var result = await RunAsync(source, original, plans, rootCount, activeRoots, requireAll, 0, true,
            metadata, occurrenceAllowed, lineBreaks, ordinary, window, null, null, null, token, openPositions, openLineSnapshot).ConfigureAwait(false);
        if (result.Evaluation is not { } evaluation || result.Navigation is not { } page) return null;
        return new NavigationEvaluation(evaluation, page.Page, page.EligibleCount, page.HasPrevious, page.HasNext)
        { Contexts = page.Contexts, EvidenceEligibleCount = page.Count, FirstOrdinal = page.FirstOrdinal };
    }

    private static async Task<(MatchEvaluation? Evaluation, LegacyMergedNavigation? Navigation)> RunAsync(
        LegacySharedReplay source, CompiledCondition original,
        IReadOnlyList<LegacyMixedLinePlan> plans, int rootCount, ulong activeRoots, bool requireAll, int maximumEvidence,
        bool explain, MetadataText? metadata, Func<long, int, bool>? occurrenceAllowed, TextLineBreaks lineBreaks,
        Func<TextReader, Action<long, int, ulong, string, int>, ulong, CancellationToken, Task<MatchEvaluation>>? ordinary,
        NavigationWindow? window, Action<long, int, ulong, string, int>? observeReport,
        Func<TextReader, Action<long, int, ulong, string, int>, Action<long, int, ConfiguredMatchTerm, ulong, string, int>, ulong, CancellationToken, Task<MatchEvaluation>>? ordinaryTerms,
        Action<long, int, ConfiguredMatchTerm, ulong, string, int>? observeTerm,
        CancellationToken token, Func<Stream>? openPositions, Func<LegacyEncryptedSnapshot>? openLineSnapshot,
        Func<long?>? confirmedClosedLineRevision = null)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(plans);
        if (rootCount is < 1 or > 64 || maximumEvidence is < 0 or > 10000) throw new ArgumentOutOfRangeException();
        if (original.RootCount != rootCount) throw new ArgumentException("规则数量不一致。", nameof(rootCount));
        var validRoots = rootCount == 64 ? ulong.MaxValue : (1UL << rootCount) - 1;
        if ((activeRoots & ~validRoots) != 0) throw new ArgumentException("规则范围无效。", nameof(activeRoots));
        var chosen = plans.ToArray();
        if (chosen.Any(plan => plan is null || plan.Matcher is null || plan.BodyIndex < 0 || plan.BodyIndex >= rootCount ||
            plan.Range?.IsValid() == false) || chosen.Select(plan => plan.BodyIndex).Distinct().Count() != chosen.Length)
            throw new ArgumentException("逐行规则无效。", nameof(plans));
        chosen = chosen.Where(plan => (activeRoots & (1UL << plan.BodyIndex)) != 0).ToArray();
        if (chosen.Length == 0) throw new ArgumentException("缺少逐行规则。", nameof(plans));
        ulong lineRoots = 0;
        foreach (var plan in chosen) lineRoots |= 1UL << plan.BodyIndex;
        var ordinaryRoots = activeRoots & ~lineRoots;
        // All roots must participate and be per-line. Ordinary roots and
        // metadata need their own partial-count semantics; inactive roots must
        // never be silently assigned a false decision.
        var partial = confirmedClosedLineRevision is not null;
        if (partial && (activeRoots != validRoots || chosen.Length != rootCount || ordinaryRoots != 0 ||
            metadata is not null || window is not null)) return (null, null);
        var revision = partial ? confirmedClosedLineRevision!() : null;
        if (partial && revision is null or <= 0) return (null, null);
        bool ConfirmLines() => !partial || confirmedClosedLineRevision!() == revision;
        var union = new LegacyPositionUnion(chosen.Length + (ordinaryRoots == 0 ? 0 : 1), rootCount, openPositions);
        Exception? unionFailure = null;
        try
        {
            var rules = Enumerable.Range(0, rootCount).Select(_ => new RuleEvaluation(MatchDecision.NotMatched, 0, true)).ToArray();
            var sourceIndex = 0;
            MatchEvaluation? ordinaryResult = null;
            var customOrdinary = ordinary is not null;
            if (ordinaryRoots != 0)
            {
                ordinary ??= (reader, observe, active, cancellation) => original.EvaluateEvidenceStreamAsync(reader, observe,
                    cancellation, () => true, occurrenceAllowed, metadata, active, lineBreaks);
                await using var lease = await source.OpenVerifiedReaderAsync(token).ConfigureAwait(false);
                var reader = lease.Reader;
                ordinaryResult = await LegacyOrdinaryUnionSource.AddAsync(reader, union, sourceIndex++,
                    Enumerable.Range(0, rootCount).ToArray(), ordinaryRoots, () => true,
                    observe => ordinary(reader, observe, ordinaryRoots, token), token).ConfigureAwait(false);
                await lease.ConfirmAsync(token).ConfigureAwait(false);
                if (!ordinaryResult.CountComplete) return (null, null);
                rules = ordinaryResult.Rules.ToArray();
            }
            foreach (var plan in chosen)
            {
                token.ThrowIfCancellationRequested();
                await using var lease = await source.OpenVerifiedReaderAsync(token).ConfigureAwait(false);
                var reader = lease.Reader;
                var result = await LegacyPerLineScanner.AddToUnionAsync(reader, plan.Matcher, plan.RequireAll, plan.Range,
                    lineBreaks, ConfirmLines, occurrenceAllowed, LegacyRowBatchMatcher.MaximumSnapshotCharacters, 10000,
                    union, sourceIndex++, plan.BodyIndex, token, openLineSnapshot,
                    confirmedClosedLinesOnly: partial, closedLineRevision: confirmedClosedLineRevision).ConfigureAwait(false);
                await lease.ConfirmAsync(token).ConfigureAwait(false);
                if (result is null) return (null, null);
                rules[plan.BodyIndex] = new(result.Decision, result.Count, result.CountComplete);
            }
            var evidence = window is null && observeReport is null
                ? await LegacyMergedEvidenceReader.ReadAsync(union, source, maximumEvidence, token).ConfigureAwait(false) : null;
            var navigation = window is not null ? await LegacyMergedNavigationReader.ReadAsync(union, source, window, token).ConfigureAwait(false) : null;
            var reportEvidence = observeReport is not null && maximumEvidence > 0 ? new List<MatchOccurrence>(Math.Min(maximumEvidence, 200)) : null;
            void ObserveReport(long offset, int length, ulong roots, string block, int start)
            {
                token.ThrowIfCancellationRequested();
                if (reportEvidence is not null && reportEvidence.Count < maximumEvidence)
                {
                    if (block is null || start < 0 || length < 1 || start > block.Length - length || roots == 0)
                        throw new InvalidDataException("报告匹配位置无法确认。");
                    var indexes = new int[BitOperations.PopCount(roots)];
                    var remaining = roots;
                    for (var index = 0; remaining != 0; index++)
                    { indexes[index] = BitOperations.TrailingZeroCount(remaining); remaining &= remaining - 1; }
                    reportEvidence.Add(new MatchOccurrence(offset, length, block.Substring(start, length)) { RuleIndexes = indexes });
                }
                observeReport!(offset, length, roots, block, start);
            }
            long? reportCount = null;
            if (observeReport is not null && observeTerm is null)
                reportCount = await LegacyMergedReportEvidence.StreamAsync(union, source, ObserveReport, token).ConfigureAwait(false);
            else if (observeReport is not null && observeTerm is not null)
            {
                var spool = new LegacyTermSpool(chosen.Length + (ordinaryRoots == 0 ? 0 : 1), rootCount, openPositions);
                Exception? spoolFailure = null;
                try
                {
                    var slots = new LegacyReportTermSlots();
                    var termSource = 0;
                    if (ordinaryRoots != 0)
                    {
                        if (customOrdinary && ordinaryTerms is null) throw new InvalidOperationException("普通规则关键词来源不可用。");
                        ordinaryTerms ??= (reader, position, term, active, cancellation) => original.EvaluateTermEvidenceAsync(reader,
                            position, term, cancellation, () => true, occurrenceAllowed, metadata, active, lineBreaks);
                        await using var lease = await source.OpenVerifiedReaderAsync(token).ConfigureAwait(false);
                        var reader = lease.Reader;
                        var evaluated = await LegacyOrdinaryTermSource.AddAsync(reader, spool, slots, termSource++,
                            Enumerable.Range(0, rootCount).ToArray(), ordinaryRoots, () => true,
                            (position, term) => ordinaryTerms(reader, position, term, ordinaryRoots, token), token).ConfigureAwait(false);
                        await lease.ConfirmAsync(token).ConfigureAwait(false);
                        if (!evaluated.CountComplete || Enumerable.Range(0, rootCount).Any(index =>
                            (ordinaryRoots & (1UL << index)) != 0 && evaluated.Rules[index] != rules[index])) return (null, null);
                    }
                    foreach (var plan in chosen)
                    {
                        token.ThrowIfCancellationRequested();
                        await using var lease = await source.OpenVerifiedReaderAsync(token).ConfigureAwait(false);
                        var reader = lease.Reader;
                        var decision = await LegacyPerLineScanner.AddTermsToSpoolAsync(reader, plan.Matcher, plan.RequireAll, plan.Range,
                            lineBreaks, ConfirmLines, occurrenceAllowed, LegacyRowBatchMatcher.MaximumSnapshotCharacters,
                            spool, slots, termSource++, plan.BodyIndex, token, openLineSnapshot,
                            confirmedClosedLinesOnly: partial, closedLineRevision: confirmedClosedLineRevision).ConfigureAwait(false);
                        await lease.ConfirmAsync(token).ConfigureAwait(false);
                        if (decision is null || decision != rules[plan.BodyIndex].Decision) return (null, null);
                    }
                    reportCount = await LegacyMergedTermReport.StreamAsync(union, spool, slots, source,
                        ObserveReport, observeTerm, token).ConfigureAwait(false);
                }
                catch (Exception error) { spoolFailure = error; throw; }
                finally { DisposePreservingFailure(spool, spoolFailure, "LegacyTermScratchCleanupFailure"); }
            }
            ConditionEvaluation[] explanations = [];
            var metadataSources = ordinaryResult?.MetadataSources ?? Search.Engine.MatchSource.None;
            IReadOnlyList<MetadataOccurrence> metadataOccurrences = [];
            if (explain || metadata is not null)
            {
                await using var lease = await source.OpenVerifiedReaderAsync(token).ConfigureAwait(false);
                var reader = lease.Reader;
                var basis = await original.EvaluateAsync(reader, !partial, maximumEvidence, token, occurrenceAllowed: occurrenceAllowed,
                    explain: explain, metadata: metadata, activeRoots: activeRoots, lineBreaks: lineBreaks).ConfigureAwait(false);
                await lease.ConfirmAsync(token).ConfigureAwait(false);
                if ((!partial && !basis.CountComplete) || (partial && basis.CountComplete) || basis.Rules.Count != rootCount ||
                    Enumerable.Range(0, rootCount).Any(index => (activeRoots & (1UL << index)) != 0 &&
                        basis.Rules[index].Decision != rules[index].Decision)) return (null, null);
                if (explain && basis.Explanations.Length != rootCount) return (null, null);
                explanations = basis.Explanations;
                metadataSources = basis.MetadataSources;
                metadataOccurrences = basis.MetadataOccurrences;
            }
            token.ThrowIfCancellationRequested();
            if (!ConfirmLines()) throw new IOException("逐行来源证明已变化，请重新检查。");
            var evaluation = new MatchEvaluation(CompiledRuleMatcher.Combine(rules.Select(rule => rule.Decision), requireAll),
                evidence?.Count ?? navigation?.Count ?? reportCount!.Value, evidence?.Occurrences ?? reportEvidence?.ToArray() ?? [], !partial)
            {
                Rules = rules, Explanations = explanations, MetadataSources = metadataSources, MetadataOccurrences = metadataOccurrences
            };
            return (evaluation, navigation);
        }
        catch (Exception error) { unionFailure = error; throw; }
        finally { DisposePreservingFailure(union, unionFailure, "LegacyPositionScratchCleanupFailure"); }
    }

    private static void DisposePreservingFailure(IDisposable disposable, Exception? failure, string key)
    {
        try { disposable.Dispose(); }
        catch (Exception cleanup) when (failure is not null) { failure.Data[key] = cleanup; }
    }
}
