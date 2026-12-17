using Search.Contracts;
using Search.Engine;

namespace Search.Application;

internal readonly record struct RuleMatchContext(ulong NameRoots, ulong BodyRoots, MetadataText? Metadata);

/// <summary>Combines names with each rule's body, keeping literal counts and offsets in the body matcher.</summary>
internal sealed partial class CompiledRuleMatcher
{
    private readonly CompiledCondition? body;
    private readonly LegacyBodyMatcher? legacy;
    private readonly int[] bodyToRoot, rootToBody;
    private readonly bool requireAll, identity, requireContentAndAnyRule;
    internal RuleNameConditions Names { get; }
    internal bool UsesMetadata => body?.UsesMetadata == true;
    internal bool UsesNames => Names.HasConditions;
    internal bool HasIncompleteLegacyCounts(MatchEvaluation evaluation) => legacy?.HasIncompleteCounts(evaluation) == true;
    internal bool HasLegacyBody(RuleMatchContext context) => legacy?.Applies(context.BodyRoots) == true;
    internal bool CanUseSpreadsheetLinePartial(RuleMatchContext context) => legacy?.HasOnlyPerLine(context.BodyRoots) == true &&
        identity && !Names.HasConditions && !requireContentAndAnyRule && body is { RootCount: > 0 and <= 64 } &&
        context.BodyRoots == (body.RootCount == 64 ? ulong.MaxValue : (1UL << body.RootCount) - 1) && context.Metadata is null;
    internal bool HasOnlyIncompleteLegacyCounts(MatchEvaluation evaluation) => legacy?.HasOnlyIncompleteLegacyCounts(evaluation) == true;

    internal CompiledRuleMatcher(ScanRequest request, IReadOnlyList<ConditionInput> inputs, int[] bodyToRoot,
        CancellationToken cancellationToken = default, Func<LegacyEncryptedSnapshot>? openLegacySnapshot = null,
        bool allowExpandedLegacy = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Names = new(request);
        requireAll = request.RuleRelation == RuleRelation.All;
        requireContentAndAnyRule = request.RequireContentAndAnyRule;
        if (requireContentAndAnyRule && (request.RuleRelation != RuleRelation.Any || request.Content is null || request.SelectedRules.Length == 0))
            throw new ArgumentException("规则组合无效。");
        this.bodyToRoot = bodyToRoot;
        rootToBody = Enumerable.Repeat(-1, Names.Count).ToArray();
        for (var index = 0; index < bodyToRoot.Length; index++) rootToBody[bodyToRoot[index]] = index;
        identity = bodyToRoot.Length == Names.Count && bodyToRoot.Select((root, index) => root == index).All(value => value);
        body = inputs.Count == 0 ? null : CompiledCondition.CompileMany(inputs, requireAll, LineEvidenceScratch.Open, cancellationToken, allowExpandedLegacy);
        cancellationToken.ThrowIfCancellationRequested();
        if (body is not null && (request.Content?.Type == ConditionType.LegacyMatchedRows ||
            request.SelectedRules.Any(rule => rule.Condition.Type == ConditionType.LegacyMatchedRows)))
            legacy = new(request, body, inputs, bodyToRoot, openLegacySnapshot, cancellationToken, allowExpandedLegacy);
    }

    internal RuleMatchContext Prepare(string path, CancellationToken token)
    {
        var matched = Names.Match(path, token);
        var metadata = UsesMetadata ? new MetadataText(Path.GetFileName(path), Path.GetDirectoryName(path) ?? "") : null;
        return PrepareMatched(matched, metadata);
    }

    internal RuleMatchContext PrepareArchiveMember(ArchiveMemberReference member, CancellationToken token)
    {
        var labels = ArchiveMemberLabels.From(member);
        var matched = Names.MatchParts(labels.FullName, labels.Name, token);
        var metadata = UsesMetadata ? new MetadataText(labels.Name, labels.Folder) : null;
        return PrepareMatched(matched, metadata);
    }

    internal RuleMatchContext PrepareMailAttachment(MailAttachmentReference attachment, CancellationToken token)
    {
        var labels = MailAttachmentContract.Describe(attachment);
        var matched = Names.MatchParts(labels.FullPath, labels.Name, token);
        var metadata = UsesMetadata ? new MetadataText(labels.Name, labels.Folder) : null;
        return PrepareMatched(matched, metadata);
    }

    private RuleMatchContext PrepareMatched(ulong matched, MetadataText? metadata)
    {
        var active = identity ? matched : 0UL;
        if (!identity)
            for (var index = 0; index < bodyToRoot.Length; index++)
                if ((matched & (1UL << bodyToRoot[index])) != 0) active |= 1UL << index;
        return new(matched, active, metadata);
    }

    internal bool NeedsBody(RuleMatchContext context) => body is not null && context.BodyRoots != 0;

    internal MatchEvaluation EvaluateEmpty(RuleMatchContext context, bool explain = false)
    {
        if (NeedsBody(context)) throw new InvalidOperationException("当前规则仍需读取正文。");
        var result = body?.Evaluate("", complete: true, maxEvidence: 0, explain: explain,
            metadata: context.Metadata, activeRoots: 0);
        return Finish(result, context, explain);
    }

    internal async Task<MatchEvaluation> EvaluateAsync(TextReader reader, RuleMatchContext context,
        bool complete = true, int maxEvidence = 200, CancellationToken cancellationToken = default,
        Func<bool>? completionProvider = null, Func<long, int, bool>? occurrenceAllowed = null, bool explain = false,
        TextLineBreaks lineBreaks = default, bool preserveUnconfirmedLegacy = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!NeedsBody(context)) return EvaluateEmpty(context, explain);
        if (preserveUnconfirmedLegacy && legacy?.Applies(context.BodyRoots) != true)
            throw new IOException("原扫描的规则状态无法确认，请重新检查。");
        var result = legacy?.Applies(context.BodyRoots) == true
            ? await legacy.EvaluateAsync(reader, complete, maxEvidence, cancellationToken, completionProvider,
                occurrenceAllowed, explain, context.Metadata, context.BodyRoots, lineBreaks, preserveUnconfirmedLegacy).ConfigureAwait(false)
            : await body!.EvaluateAsync(reader, complete, maxEvidence, cancellationToken,
                completionProvider, occurrenceAllowed, explain, context.Metadata, activeRoots: context.BodyRoots,
                lineBreaks: lineBreaks).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return Finish(result, context, explain);
    }

    internal async Task<MatchEvaluation> EvaluateAlternativeEvidenceAsync(TextReader reader, RuleMatchContext context,
        Action<long, int, int, ulong, string, int> observe, CancellationToken token, Func<bool> complete,
        Func<long, int, bool>? allowed = null, int maxEvidence = 0, bool explain = false, bool preserveUnconfirmedLegacy = false,
        TextLineBreaks lineBreaks = default, Action? resetEvidence = null, Func<bool>? capturedSnapshotComplete = null,
        Action? confirmedPartialRows = null, Func<long?>? confirmedClosedLineRevision = null)
    {
        ArgumentNullException.ThrowIfNull(reader); ArgumentNullException.ThrowIfNull(observe);
        ArgumentNullException.ThrowIfNull(complete); token.ThrowIfCancellationRequested();
        if (!NeedsBody(context)) return EvaluateEmpty(context, explain);
        if (preserveUnconfirmedLegacy && legacy?.Applies(context.BodyRoots) != true)
            throw new IOException("原扫描的规则状态无法确认，请重新检查。");
        var result = legacy?.Applies(context.BodyRoots) == true
            ? await legacy.EvaluateAlternativeAsync(reader, MapEvidence, token, complete, allowed, context.Metadata,
                context.BodyRoots, maxEvidence, explain, preserveUnconfirmedLegacy, lineBreaks, resetEvidence,
                capturedSnapshotComplete, confirmedPartialRows,
                CanUseSpreadsheetLinePartial(context) ? confirmedClosedLineRevision : null).ConfigureAwait(false)
            : await body!.EvaluateAlternativeEvidenceAsync(reader, MapEvidence, token, complete,
                allowed, context.Metadata, context.BodyRoots, maxEvidence, explain, lineBreaks: lineBreaks).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Finish(result, context, explain);

        void MapEvidence(long offset, int length, int word, ulong roots, string block, int start)
        {
            token.ThrowIfCancellationRequested();
            if (!identity)
            {
                ulong mapped = 0;
                while (roots != 0)
                {
                    var index = System.Numerics.BitOperations.TrailingZeroCount(roots);
                    mapped |= 1UL << bodyToRoot[index]; roots &= roots - 1;
                }
                roots = mapped;
            }
            observe(offset, length, word, roots, block, start);
        }
    }

    internal async Task<MatchEvaluation> StreamEvidenceAsync(TextReader reader, RuleMatchContext context,
        Action<long, int, ulong, string, int> observe, Func<bool> complete, Func<long, int, bool>? allowed,
        CancellationToken token, TextLineBreaks lineBreaks = default, Action? reset = null,
        Action<ReadOnlyMemory<char>>? replaySource = null)
    {
        ArgumentNullException.ThrowIfNull(reader); ArgumentNullException.ThrowIfNull(observe);
        ArgumentNullException.ThrowIfNull(complete); token.ThrowIfCancellationRequested();
        if (!NeedsBody(context)) return EvaluateEmpty(context, true);
        void MapEvidence(long offset, int length, ulong roots, string block, int start)
        {
            token.ThrowIfCancellationRequested();
            if (!identity)
            {
                ulong mapped = 0;
                while (roots != 0)
                {
                    var index = System.Numerics.BitOperations.TrailingZeroCount(roots);
                    mapped |= 1UL << bodyToRoot[index]; roots &= roots - 1;
                }
                roots = mapped;
            }
            observe(offset, length, roots, block, start);
        }
        var result = legacy?.Applies(context.BodyRoots) == true
            ? await legacy.StreamEvidenceAsync(reader, MapEvidence, complete, allowed, context.Metadata, context.BodyRoots, lineBreaks, token, reset, replaySource).ConfigureAwait(false)
            : await body!.EvaluateEvidenceStreamAsync(reader, MapEvidence, token, complete, allowed, context.Metadata, context.BodyRoots, lineBreaks).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Finish(result, context, true);
    }

    // Draft: the engine navigation result must carry ContextOffset/ContextText from the same block.
    // A null requestedRoot selects all body roots; a non-null value is a full request root index,
    // not an index in the compact body-only matcher.
    internal async Task<NavigationEvaluation> NavigateAsync(TextReader reader, RuleMatchContext context,
        NavigationCursor? cursor, bool backward, int pageSize, int? requestedRoot,
        Func<bool> complete, Func<long, int, bool>? allowed, CancellationToken token, TextLineBreaks lineBreaks = default,
        bool preserveUnconfirmedLegacy = false)
    {
        ArgumentNullException.ThrowIfNull(reader);
        token.ThrowIfCancellationRequested();
        if (requestedRoot is { } selectedRoot && (selectedRoot < 0 || selectedRoot >= Names.Count))
            throw new ArgumentException("规则位置无效。");
        if (!NeedsBody(context))
            return new(EvaluateEmpty(context), [], 0, false, false);
        ulong included = ulong.MaxValue;
        if (requestedRoot is { } root)
        {
            var bodyIndex = rootToBody[root];
            included = bodyIndex < 0 ? 0UL : 1UL << bodyIndex;
        }
        var window = new NavigationWindow(cursor, backward, pageSize, IncludedRoots: included);
        if (preserveUnconfirmedLegacy && legacy?.Applies(context.BodyRoots) != true)
            throw new IOException("原扫描的规则状态无法确认，请重新检查。");
        var navigation = legacy?.Applies(context.BodyRoots) == true
            ? await legacy.NavigateAsync(reader, window, complete, allowed, context.Metadata, context.BodyRoots, lineBreaks, token,
                preserveUnconfirmedLegacy).ConfigureAwait(false)
            : await body!.EvaluateNavigationAsync(reader, window,
                maxEvidence: 0, cancellationToken: token, completionProvider: complete,
                occurrenceAllowed: allowed, explain: true, metadata: context.Metadata, activeRoots: context.BodyRoots,
                lineBreaks: lineBreaks).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var mapped = identity ? navigation.Page : navigation.Page.Select(hit => hit with
            { RuleIndexes = hit.RuleIndexes.Select(index => bodyToRoot[index]).ToArray() }).ToArray();
        return navigation with { Evaluation = Finish(navigation.Evaluation, context, true), Page = mapped };
    }

    internal async Task<TextScanResult> EvaluateUntilAsync(TextReader reader, RuleMatchContext context,
        bool complete = true, int maxEvidence = 200, CancellationToken cancellationToken = default,
        Func<bool>? completionProvider = null, Func<long, int, bool>? occurrenceAllowed = null, bool explain = false,
        TextLineBreaks lineBreaks = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();
        if (!NeedsBody(context)) return new(EvaluateEmpty(context, explain), 0, 0, false);
        var result = legacy?.Applies(context.BodyRoots) == true
            ? await legacy.EvaluateUntilAsync(reader, complete, maxEvidence, cancellationToken, completionProvider,
                occurrenceAllowed, explain, context.Metadata, context.BodyRoots, lineBreaks).ConfigureAwait(false)
            : await body!.EvaluateUntilAsync(reader, IsFinal, complete, maxEvidence, cancellationToken,
                completionProvider, occurrenceAllowed, explain, context.Metadata, context.BodyRoots, lineBreaks).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result with { Evaluation = Finish(result.Evaluation, context, explain) };

        bool IsFinal(ReadOnlySpan<MatchDecision> decisions)
        {
            if (requireContentAndAnyRule)
            {
                Span<MatchStatus> outcomes = stackalloc MatchStatus[rootToBody.Length];
                for (var index = 0; index < rootToBody.Length; index++)
                {
                    var source = rootToBody[index];
                    outcomes[index] = (MatchStatus)((context.NameRoots & (1UL << index)) == 0 ? MatchDecision.NotMatched
                        : source < 0 ? MatchDecision.Matched : decisions[source]);
                }
                return RuleResultLogic.Combine(outcomes, RuleRelation.Any, requireFirst: true) != MatchStatus.Undetermined;
            }
            var unknown = false;
            for (var index = 0; index < rootToBody.Length; index++)
            {
                var source = rootToBody[index];
                var decision = (context.NameRoots & (1UL << index)) == 0 ? MatchDecision.NotMatched
                    : source < 0 ? MatchDecision.Matched : decisions[source];
                if (requireAll && decision == MatchDecision.NotMatched || !requireAll && decision == MatchDecision.Matched)
                    return true;
                unknown |= decision == MatchDecision.Undetermined;
            }
            return !unknown;
        }
    }

    private MatchEvaluation Finish(MatchEvaluation? result, RuleMatchContext context, bool explain)
    {
        if (identity && !Names.HasConditions && !requireContentAndAnyRule) return result!;
        var rules = new RuleEvaluation[Names.Count];
        var explanations = explain ? new ConditionEvaluation[Names.Count] : [];
        for (var index = 0; index < rules.Length; index++)
        {
            var eligible = (context.NameRoots & (1UL << index)) != 0;
            var source = rootToBody[index];
            rules[index] = !eligible ? new(MatchDecision.NotMatched, 0, true) : source < 0
                ? new(MatchDecision.Matched, 0, true) : result!.Rules[source];
            if (explain) explanations[index] = source < 0
                ? new(rules[index].Decision, [], []) : result!.Explanations[source];
        }
        var decision = requireContentAndAnyRule
            ? (MatchDecision)RuleResultLogic.Combine(rules.Select(rule => (MatchStatus)rule.Decision).ToArray(), RuleRelation.Any, requireFirst: true)
            : Combine(rules.Select(rule => rule.Decision), requireAll);
        return new(decision, result?.Count ?? 0,
            result is null ? [] : identity ? result.Occurrences : result.Occurrences.Select(hit => hit with
            { RuleIndexes = hit.RuleIndexes.Select(index => bodyToRoot[index]).ToArray() }).ToArray(), result?.CountComplete ?? true)
        {
            Rules = rules, Explanations = explanations, MetadataSources = result?.MetadataSources ?? Search.Engine.MatchSource.None,
            MetadataOccurrences = result is null ? [] : identity ? result.MetadataOccurrences : result.MetadataOccurrences.Select(hit => hit with
            { RuleIndexes = hit.RuleIndexes.Select(index => bodyToRoot[index]).ToArray() }).ToArray()
        };
    }

    internal static MatchDecision Combine(IEnumerable<MatchDecision> decisions, bool requireAll)
    {
        var unknown = false;
        foreach (var value in decisions)
        {
            if (requireAll && value == MatchDecision.NotMatched) return MatchDecision.NotMatched;
            if (!requireAll && value == MatchDecision.Matched) return MatchDecision.Matched;
            unknown |= value == MatchDecision.Undetermined;
        }
        return unknown ? MatchDecision.Undetermined : requireAll ? MatchDecision.Matched : MatchDecision.NotMatched;
    }
}
