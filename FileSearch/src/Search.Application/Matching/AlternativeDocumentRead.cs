using System.IO;
using Search.Engine;
using Search.Contracts;

namespace Search.Application;

internal sealed record AlternativeDocumentResult(MatchEvaluation Physical, AlternativeCounts Logical, AlternativeNavigationPage Page)
{
    internal NavigationCursor? ResolvedAnchor { get; init; }
    internal AlternativeAnchorReplay? AnchorReplay { get; init; }
    // This path deliberately carries no detailed condition explanation.
    internal bool ConfirmedPartialLines { get; init; }
}
internal sealed record AlternativeScanResult(MatchEvaluation Physical, AlternativeCounts? Logical, AlternativeNavigationPage? Page)
{
    internal string? ConfirmedPartialSourceHash { get; init; }
    internal IReadOnlyList<ContentRange>? ConfirmedPartialRanges { get; init; }
    internal IReadOnlyList<ContentAlternativeGroup>? ConfirmedPartialGroups { get; init; }
}

internal static class AlternativeDocumentRead
{
    private static (ContentRange[] Ranges, ContentAlternativeGroup[] Groups) CaptureLayout(
        ContentReadSession session, IReadOnlyList<ContentAlternativeGroup> sourceGroups, CancellationToken token)
    {
        var sourceRanges = session.MatchRanges ?? throw new InvalidDataException("文档匹配范围无法确认。");
        var ranges = sourceRanges.ToArray();
        if (ranges.Any(range => range is null)) throw new InvalidDataException("文档匹配范围无法确认。");
        return (ranges, ContentAlternativeGroup.Freeze(sourceGroups, ranges, token));
    }

    private static bool LayoutMatches(ContentReadSession session, ContentRange[] ranges, ContentAlternativeGroup[] groups) =>
        session.MatchRanges is { } currentRanges && session.AlternativeGroups is { } currentGroups &&
        currentRanges.SequenceEqual(ranges) && currentGroups.SequenceEqual(groups);

    // Do not let an optional reader's capability flag alone authorize partial evidence.
    // Each gate is rechecked because the source can become invalid during the read.
    private static bool ConfirmedExtractedSnapshot(ContentReadSession session, string? expectedHash) =>
        session.Coverage == ReadCoverage.Partial && session.HasCompleteExtractedSnapshot &&
        !session.Protected && !session.SourceChangedDuringRead && session.AlternativeGroupsConfirmed &&
        session.ContentStatus == PreviewContentStatus.Available &&
        expectedHash is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit) &&
        string.Equals(session.SourceHash, hash, StringComparison.OrdinalIgnoreCase);

    internal static async Task<AlternativeScanResult> ReadForScanAsync(ContentReadSession session, TextReader reader,
        CompiledRuleMatcher matcher, RuleMatchContext context, string[] ids, int maxCellEvidence, long maxComparisons,
        Func<long, int, bool> allowed, Func<long, string?> describe, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(session); ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(matcher); ArgumentNullException.ThrowIfNull(allowed);
        token.ThrowIfCancellationRequested();
        var sourceGroups = session.AlternativeGroups ?? throw new InvalidDataException("文档内容关联无法确认。");
        if (session.Protected || session.Provider != "document:segments-v1" || sourceGroups.Count == 0 && !session.AlternativeGroupsConfirmed ||
            !matcher.NeedsBody(context)) throw new InvalidOperationException("文档不适用合并位置读取。");
        var (ranges, groups) = CaptureLayout(session, sourceGroups, token);
        var capturedSourceHash = session.Coverage == ReadCoverage.Partial && session.HasCompleteExtractedSnapshot
            ? session.SourceHash : null;
        var lineProof = matcher.CanUseSpreadsheetLinePartial(context) ? SpreadsheetLfLineProof.TryCreate(session, session.LineBreaks, token) : null;
        Func<long?>? lineRevision = lineProof is null ? null : lineProof.Revision;
        var budget = new AlternativeWorkBudget(maxComparisons); var reducer = new AlternativeCountReducer(budget);
        AlternativeNavigationCollector NewNavigation() => new(ranges, groups, ids, null, null, false, 200, 32768,
            maxCellEvidence, maxComparisons, describe, token,
            (group, roots) => reducer.TryAdd(group, roots, token, out var aligned) ? aligned : throw new AlternativeCapacityException(), budget,
            (group, paired, roots) => reducer.AddLarge(group, paired, roots, token));
        var navigation = NewNavigation();
        var fallback = false;
        var confirmedPartialRows = false;
        void Observe(long offset, int length, int word, ulong roots, string block, int start)
        {
            if (fallback) return;
            try { navigation.Observe(offset, length, word, roots, block, start); }
            catch (AlternativeCapacityException) { fallback = true; }
        }
        try
        {
            void ResetEvidence()
            {
                navigation.Dispose();
                budget = new AlternativeWorkBudget(maxComparisons);
                reducer = new AlternativeCountReducer(budget);
                navigation = NewNavigation();
                fallback = false;
                confirmedPartialRows = false;
            }
            var physical = await matcher.EvaluateAlternativeEvidenceAsync(reader, context, Observe, token,
                () => session.Coverage == Search.Contracts.ReadCoverage.Complete, allowed, maxEvidence: 200,
                lineBreaks: session.LineBreaks, resetEvidence: ResetEvidence,
                capturedSnapshotComplete: () => ConfirmedExtractedSnapshot(session, capturedSourceHash),
                confirmedPartialRows: () => confirmedPartialRows = true, confirmedClosedLineRevision: lineRevision).ConfigureAwait(false);
            AlternativeScanResult Result(AlternativeCounts? logical, AlternativeNavigationPage? page) =>
                new(physical, logical, page)
                {
                    ConfirmedPartialSourceHash = confirmedPartialRows ? capturedSourceHash : null,
                    ConfirmedPartialRanges = confirmedPartialRows ? Array.AsReadOnly(ranges.Select(range => range with { }).ToArray()) : null,
                    ConfirmedPartialGroups = confirmedPartialRows ? Array.AsReadOnly(groups.Select(group => group with { }).ToArray()) : null
                };
            void RequireConfirmedPartialSnapshot()
            {
                if (confirmedPartialRows && (!ConfirmedExtractedSnapshot(session, capturedSourceHash) ||
                    lineProof is not null && lineProof.Revision() is null ||
                    !LayoutMatches(session, ranges, groups)))
                    throw new IOException("提取内容、文件身份或关联范围无法确认，请重新检查。");
            }
            token.ThrowIfCancellationRequested();
            if (!LayoutMatches(session, ranges, groups))
                throw new InvalidDataException("文档内容范围已变化。");
            RequireConfirmedPartialSnapshot();
            // Only a confirmed captured snapshot can expose grouped partial evidence.
            // The emitted rows are closed; unseen rows and overall decisions may
            // remain undetermined. CountComplete still reflects file coverage.
            if (fallback || matcher.HasIncompleteLegacyCounts(physical) &&
                (session.Coverage != ReadCoverage.Complete && !confirmedPartialRows ||
                 !matcher.HasOnlyIncompleteLegacyCounts(physical)))
            {
                RequireConfirmedPartialSnapshot();
                return Result(null, null);
            }
            try
            {
                var page = navigation.Complete(); var logical = reducer.Complete(physical);
                if (logical.Rules.Length != ids.Length || page.EligibleCount != logical.Total)
                    throw new InvalidDataException("文档匹配统计与位置无法确认。");
                RequireConfirmedPartialSnapshot();
                return Result(logical, page);
            }
            catch (AlternativeCapacityException)
            {
                RequireConfirmedPartialSnapshot();
                return Result(null, null);
            }
        }
        finally { navigation.Dispose(); }
    }

    internal static async Task<AlternativeDocumentResult> ReadAsync(ContentReadSession session, TextReader reader,
        CompiledRuleMatcher matcher, RuleMatchContext context, string[] ids, int? selectedRoot,
        NavigationCursor? cursor, bool backward, int pageSize, int maxCharacters, int maxCellEvidence,
        long maxComparisons, Func<long, int, bool> allowed, Func<long, string?> describe, CancellationToken token,
        NavigationCursor? anchor = null, AlternativeAnchorReplay? replay = null, Action<Search.Contracts.HitNavigationLocation>? onLocation = null,
        Action<long, int, ConfiguredMatchTerm, ulong, string, int>? observeTerms = null,
        bool preserveUnconfirmedLegacy = false, bool allowUnconfirmedExplanation = false, Action? resetExternalEvidence = null,
        Action<ReadOnlyMemory<char>>? replaySource = null, bool requireExplanation = true)
    {
        ArgumentNullException.ThrowIfNull(session); ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(matcher); ArgumentNullException.ThrowIfNull(allowed);
        if (replaySource is not null && resetExternalEvidence is null)
            throw new ArgumentException("报告正文重读需要重置暂存。");
        token.ThrowIfCancellationRequested();
        var sourceGroups = session.AlternativeGroups ?? throw new InvalidDataException("文档内容关联无法确认。");
        if (session.Protected || session.Provider != "document:segments-v1" || sourceGroups.Count == 0 && !session.AlternativeGroupsConfirmed ||
            !matcher.NeedsBody(context)) throw new InvalidOperationException("文档不适用合并位置读取。");
        var (ranges, groups) = CaptureLayout(session, sourceGroups, token);
        var capturedSourceHash = session.Coverage == ReadCoverage.Partial && session.HasCompleteExtractedSnapshot
            ? session.SourceHash : null;
        var lineProof = !preserveUnconfirmedLegacy && (!requireExplanation || onLocation is null && observeTerms is null) &&
            matcher.CanUseSpreadsheetLinePartial(context)
            ? SpreadsheetLfLineProof.TryCreate(session, session.LineBreaks, token) : null;
        Func<long?>? lineRevision = lineProof is null ? null : lineProof.Revision;
        var budget = new AlternativeWorkBudget(maxComparisons);
        var reducer = new AlternativeCountReducer(budget);
        var confirmedPartialRows = false;
        AlternativeNavigationCollector NewNavigation() => new(ranges, groups, ids, selectedRoot, cursor, backward,
            pageSize, maxCharacters, maxCellEvidence, maxComparisons, describe, token,
            (group, roots) => reducer.TryAdd(group, roots, token, out var aligned) ? aligned : throw new AlternativeCapacityException(), budget,
            (group, paired, roots) => reducer.AddLarge(group, paired, roots, token), anchor, replay, onLocation);
        var navigation = NewNavigation();
        try
        {
            void ResetEvidence()
            {
                resetExternalEvidence?.Invoke();
                navigation.Dispose();
                budget = new AlternativeWorkBudget(maxComparisons);
                reducer = new AlternativeCountReducer(budget);
                navigation = NewNavigation();
                confirmedPartialRows = false;
            }
            var useTermStream = lineProof is not null && !requireExplanation || observeTerms is not null || onLocation is not null && !preserveUnconfirmedLegacy &&
                matcher.HasLegacyBody(context);
            var physical = !useTermStream
            ? await matcher.EvaluateAlternativeEvidenceAsync(reader, context,
                (offset, length, word, roots, block, start) => navigation.Observe(offset, length, word, roots, block, start), token,
                () => session.Coverage == Search.Contracts.ReadCoverage.Complete, allowed, maxEvidence: 200, explain: true,
                preserveUnconfirmedLegacy: preserveUnconfirmedLegacy, lineBreaks: session.LineBreaks,
                resetEvidence: onLocation is null || resetExternalEvidence is not null ? ResetEvidence : null,
                capturedSnapshotComplete: () => ConfirmedExtractedSnapshot(session, capturedSourceHash),
                confirmedPartialRows: () => confirmedPartialRows = true, confirmedClosedLineRevision: lineRevision).ConfigureAwait(false)
            : await matcher.StreamTermEvidenceAsync(reader, context, (_, _, _, _, _) => { },
                (offset, length, term, roots, block, start) =>
                {
                    if (session.ContentStatusAt(offset) != PreviewContentStatus.Available ||
                        session.ContentStatusAt(offset + length - 1) != PreviewContentStatus.Available)
                        throw new InvalidDataException("报告词语的内容无法确认。");
                    navigation.Observe(offset, length, term.Slot, roots, block, start);
                    observeTerms?.Invoke(offset, length, term, roots, block, start);
                }, () => session.Coverage == Search.Contracts.ReadCoverage.Complete, allowed, token, session.LineBreaks,
                reset: resetExternalEvidence is null ? null : ResetEvidence, replaySource: replaySource,
                capturedSnapshotComplete: () => ConfirmedExtractedSnapshot(session, capturedSourceHash),
                confirmedPartialRows: () => confirmedPartialRows = true, confirmedClosedLineRevision: lineRevision).ConfigureAwait(false);
            var canExplainUnconfirmed = allowUnconfirmedExplanation && preserveUnconfirmedLegacy && selectedRoot is null &&
                onLocation is null && observeTerms is null;
            var canNavigateConfirmedPartial = confirmedPartialRows && ConfirmedExtractedSnapshot(session, capturedSourceHash);
            if (matcher.HasIncompleteLegacyCounts(physical) &&
                (observeTerms is not null && !canNavigateConfirmedPartial || session.Coverage != ReadCoverage.Complete && !canNavigateConfirmedPartial ||
                 !canNavigateConfirmedPartial && !canExplainUnconfirmed && (selectedRoot is not { } selected || selected < 0 ||
                    selected >= physical.Rules.Count || !physical.Rules[selected].CountComplete) ||
                 !matcher.HasOnlyIncompleteLegacyCounts(physical)))
                throw new LegacyEvidenceUnavailableException();
            var page = navigation.Complete(); var logical = reducer.Complete(physical);
            token.ThrowIfCancellationRequested();
            if (!LayoutMatches(session, ranges, groups) ||
                logical.Rules.Length != ids.Length || page.EligibleCount != (selectedRoot is { } root ? logical.Rules[root] : logical.Total))
                throw new InvalidDataException("文档匹配统计与位置无法确认。");
            if (confirmedPartialRows && (!ConfirmedExtractedSnapshot(session, capturedSourceHash) ||
                lineProof is not null && lineProof.Revision() is null))
                throw new IOException("提取内容或文件身份无法确认，请重新检查。");
            return new(physical, logical, page) { ResolvedAnchor = navigation.ResolvedAnchor, AnchorReplay = navigation.AnchorReplay,
                ConfirmedPartialLines = confirmedPartialRows && lineProof is not null && !requireExplanation };
        }
        finally { navigation.Dispose(); }
    }
}
