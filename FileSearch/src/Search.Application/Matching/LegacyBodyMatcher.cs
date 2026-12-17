using Search.Contracts;
using Search.Engine;

namespace Search.Application;

/// <summary>
/// Optional row-counting strategy. It selects rows from one bounded, immutable body,
/// then lets the normal engine count and navigate their positive positions. Recompiling
/// the selected roots also preserves word-slot identity for alternative representations.
/// </summary>
internal sealed partial class LegacyBodyMatcher
{
    internal const string UnavailableReason = "文件较长、读取不完整或条件暂时无法确认，符合条件的命中次数未确定。已保留文件匹配结果。";
    private static readonly SemaphoreSlim SnapshotSlots = new(2);
    private readonly CompiledCondition original;
    private readonly ConditionInput[] inputs;
    private readonly RowPlan[] plans;
    private readonly bool requireAll;
    private readonly bool allowExpandedLegacy;
    private readonly int resultRoots;
    private readonly Func<LegacyEncryptedSnapshot> openSnapshot;
    private readonly ulong legacyRoots, legacyResultRoots, validRoots;
    private readonly ulong perLineRoots;
    private sealed record RowPlan(int Body, int Root, RuleCondition Condition, LegacyRowBatchMatcher Matcher);

    internal LegacyBodyMatcher(ScanRequest request, CompiledCondition original, IReadOnlyList<ConditionInput> inputs, int[] bodyToRoot,
        Func<LegacyEncryptedSnapshot>? openSnapshot = null, CancellationToken cancellationToken = default, bool allowExpandedLegacy = false)
    {
        this.original = original;
        this.allowExpandedLegacy = allowExpandedLegacy;
        this.openSnapshot = openSnapshot ?? (() => new LegacyEncryptedSnapshot());
        this.inputs = inputs.ToArray();
        requireAll = request.RuleRelation == RuleRelation.All;
        resultRoots = request.SelectedRules.Length + (request.Content is null ? 0 : 1);
        validRoots = inputs.Count == 64 ? ulong.MaxValue : (1UL << inputs.Count) - 1;
        var conditions = (request.Content is null ? Enumerable.Empty<RuleCondition>() : new[] { request.Content })
            .Concat(request.SelectedRules.Select(rule => rule.Condition)).ToArray();
        plans = bodyToRoot.Select((root, body) => (root, body, condition: conditions[root]))
            .Where(item => item.condition.Type == ConditionType.LegacyMatchedRows)
            .Select(item => new RowPlan(item.body, item.root, allowExpandedLegacy ? RuleTemplates.CopyExpandedLegacy(item.condition) : RuleTemplates.CopyPreviousBudget(item.condition),
                new LegacyRowBatchMatcher(item.condition.Children, inputs[item.body].MatchCase, cancellationToken,
                    metadataSources: inputs[item.body].MetadataSources, bodyLines: item.condition.BodyLines, allowExpandedLegacy: allowExpandedLegacy))).ToArray();
        foreach (var plan in plans)
        {
            legacyRoots |= 1UL << plan.Body;
            legacyResultRoots |= 1UL << plan.Root;
            if (plan.Condition.BodyLineByLine) perLineRoots |= 1UL << plan.Body;
        }
    }

    internal bool Applies(ulong activeRoots) => (legacyRoots & activeRoots) != 0;
    internal bool HasPerLine(ulong activeRoots) => (perLineRoots & activeRoots) != 0;
    internal bool HasOnlyPerLine(ulong activeRoots) => activeRoots != 0 && (perLineRoots & activeRoots) == activeRoots;
    internal bool HasIncompleteCounts(MatchEvaluation mapped)
    {
        RequireResultRoots(mapped);
        foreach (var plan in plans)
            if (!mapped.Rules[plan.Root].CountComplete) return true;
        return false;
    }

    internal bool HasOnlyIncompleteLegacyCounts(MatchEvaluation mapped)
    {
        RequireResultRoots(mapped);
        var hasIncompleteLegacy = false;
        for (var index = 0; index < mapped.Rules.Count; index++)
        {
            if (mapped.Rules[index].CountComplete) continue;
            if (index >= 64 || (legacyResultRoots & (1UL << index)) == 0) return false;
            hasIncompleteLegacy = true;
        }
        return hasIncompleteLegacy;
    }

    private void RequireResultRoots(MatchEvaluation mapped)
    {
        if (mapped.Rules.Count != resultRoots) throw new InvalidDataException("规则计数结果不完整，请重新检查。");
    }

    // Used only by the rule-aware matcher. Ordinary engine callers must not discard the
    // counting discriminator merely because its matching decision is an AND/OR group.
    internal static Condition DecisionCondition(RuleCondition condition, bool allowExpandedLegacy = false) =>
        RuleTemplates.ToEngine(Ordinary(condition, condition.Children), allowExpandedLegacy);

    private static RuleCondition Ordinary(RuleCondition root, RuleCondition[] rows) => rows.Length == 0
        // The engine rejects an empty group. A negated literal emits no positive
        // positions; Finish replaces its decision with the already determined row result.
        ? new RuleCondition { Type = ConditionType.Not, Children = [new RuleCondition { Words = ["x"] }] }
        : root with { Type = root.RequireAll ? ConditionType.All : ConditionType.Any, RequireAll = false, LegacyRows = null, Children = rows };

    internal async Task<MatchEvaluation> EvaluateAsync(TextReader reader, bool complete, int maxEvidence, CancellationToken token,
        Func<bool>? completionProvider, Func<long, int, bool>? allowed, bool explain, MetadataText? metadata,
        ulong activeRoots, TextLineBreaks lineBreaks, bool preserveUnconfirmedLegacy = false)
    {
        using var slot = await EnterAsync(token).ConfigureAwait(false);
        if (preserveUnconfirmedLegacy)
            return await EvaluateFallbackAsync(reader, complete, maxEvidence, token, completionProvider, allowed,
                explain, metadata, activeRoots, legacyRoots & activeRoots, lineBreaks).ConfigureAwait(false);
        if ((perLineRoots & activeRoots) != 0)
            return await EvaluatePerLineAsync(reader, complete, maxEvidence, token, completionProvider, allowed,
                explain, metadata, activeRoots, lineBreaks).ConfigureAwait(false);
        await using var prepared = await PrepareAsync(reader, complete, completionProvider, allowed, explain, metadata, activeRoots, lineBreaks, token,
            fallbackEvidence: maxEvidence).ConfigureAwait(false);
        try { return await EvaluatePreparedAsync(prepared, complete, maxEvidence, token, completionProvider, allowed, explain, metadata, activeRoots, lineBreaks).ConfigureAwait(false); }
        catch (Exception error) { await prepared.DisposeAfterFailureAsync(error).ConfigureAwait(false); throw; }
    }

    internal async Task<TextScanResult> EvaluateUntilAsync(TextReader reader, bool complete, int maxEvidence, CancellationToken token,
        Func<bool>? completionProvider, Func<long, int, bool>? allowed, bool explain, MetadataText? metadata,
        ulong activeRoots, TextLineBreaks lineBreaks)
    {
        // A positive early hit cannot settle a row containing a negative condition.
        // This optional mode deliberately finishes the read rather than freezing false counts.
        using var slot = await EnterAsync(token).ConfigureAwait(false);
        if ((perLineRoots & activeRoots) != 0)
            return await EvaluatePerLineDetailedAsync(reader, complete, maxEvidence, token, completionProvider, allowed,
                explain, metadata, activeRoots, lineBreaks).ConfigureAwait(false);
        await using var prepared = await PrepareAsync(reader, complete, completionProvider, allowed, explain, metadata, activeRoots, lineBreaks, token,
            fallbackEvidence: maxEvidence).ConfigureAwait(false);
        try
        {
            var evaluation = await EvaluatePreparedAsync(prepared, complete, maxEvidence, token, completionProvider, allowed, explain, metadata, activeRoots, lineBreaks).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var characters = prepared.SourceCharacters ?? prepared.Reader.CharactersRead;
            return new(evaluation, characters, characters, false);
        }
        catch (Exception error) { await prepared.DisposeAfterFailureAsync(error).ConfigureAwait(false); throw; }
    }

    private async Task<MatchEvaluation> EvaluatePreparedAsync(Prepared prepared, bool complete, int maxEvidence, CancellationToken token,
        Func<bool>? completionProvider, Func<long, int, bool>? allowed, bool explain, MetadataText? metadata,
        ulong activeRoots, TextLineBreaks lineBreaks)
    {
        if (prepared.Available)
        {
            try
            {
                var result = await prepared.Matcher.EvaluateAsync(prepared.Reader, complete, maxEvidence, token, completionProvider,
                    allowed, explain, metadata, activeRoots, lineBreaks).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                prepared.RequireConfirmedReplay(token);
                return Finish(result, prepared);
            }
            catch (IOException error) when (prepared.ReplaySource is null && error is not LegacyTextReplayUnconfirmedException &&
                !LegacySnapshotCleanup.HasUnconfirmedCleanup(error) && prepared.Backup is not null)
            {
                token.ThrowIfCancellationRequested();
                await using var recovered = await TryRecoverFinalReplayAsync(prepared, token, error).ConfigureAwait(false);
                if (recovered is not null)
                    return await EvaluatePreparedAsync(recovered, complete, maxEvidence, token, completionProvider, allowed,
                        explain, metadata, activeRoots, lineBreaks).ConfigureAwait(false);
                return BackupResult(prepared);
            }
        }
        token.ThrowIfCancellationRequested();
        if (prepared.Backup is not null) return BackupResult(prepared);
        return await EvaluateFallbackAsync(prepared.Reader, complete, maxEvidence, token, completionProvider, allowed,
            explain, metadata, activeRoots, prepared.LegacyRoots, lineBreaks).ConfigureAwait(false);
    }

    private async Task<MatchEvaluation> EvaluateFallbackAsync(TextReader reader, bool complete, int maxEvidence, CancellationToken token,
        Func<bool>? completionProvider, Func<long, int, bool>? allowed, bool explain, MetadataText? metadata,
        ulong activeRoots, ulong excluded, TextLineBreaks lineBreaks)
    {
        // The cursor suppresses the page while retaining the complete ordinary union count.
        var window = new NavigationWindow(new(long.MaxValue - 1, 1), false, 1, IncludedRoots: validRoots & ~excluded);
        var ordinary = await original.EvaluateNavigationWithEvidenceRootsAsync(reader, window, complete, maxEvidence, token,
            completionProvider, allowed, explain, metadata, activeRoots, lineBreaks, validRoots & ~excluded).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Unavailable(ordinary.Evaluation, excluded, ordinary.EligibleCount);
    }

    internal async Task<NavigationEvaluation> NavigateAsync(TextReader reader, NavigationWindow window, Func<bool> complete,
        Func<long, int, bool>? allowed, MetadataText? metadata, ulong activeRoots, TextLineBreaks lineBreaks, CancellationToken token,
        bool preserveUnconfirmedLegacy = false)
    {
        using var slot = await EnterAsync(token).ConfigureAwait(false);
        if (preserveUnconfirmedLegacy)
            return await NavigateFallbackAsync(reader, window, complete, allowed, metadata, activeRoots,
                legacyRoots & activeRoots, lineBreaks, token).ConfigureAwait(false);
        if ((perLineRoots & activeRoots) != 0)
            return await NavigatePerLineAsync(reader, window, complete, allowed, metadata, activeRoots, lineBreaks, token).ConfigureAwait(false);
        await using var prepared = await PrepareAsync(reader, false, complete, allowed, true, metadata, activeRoots, lineBreaks, token,
            fallbackWindow: window).ConfigureAwait(false);
        try
        {
        token.ThrowIfCancellationRequested();
        if (!prepared.Available)
        {
            if (prepared.Backup is not null && !prepared.BackupIsRequestedPage) throw new LegacyEvidenceUnavailableException();
            return await NavigateFallbackAsync(prepared.Reader, window, complete, allowed, metadata, activeRoots,
                prepared.LegacyRoots, lineBreaks, token, prepared.Backup).ConfigureAwait(false);
        }
        try
        {
            var result = await prepared.Matcher.EvaluateNavigationAsync(prepared.Reader, window, maxEvidence: 0,
                cancellationToken: token, completionProvider: complete, occurrenceAllowed: allowed, explain: true,
                metadata: metadata, activeRoots: activeRoots, lineBreaks: lineBreaks).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            prepared.RequireConfirmedReplay(token);
            return result with { Evaluation = Finish(result.Evaluation, prepared) };
        }
        catch (IOException error) when (prepared.ReplaySource is null && error is not LegacyTextReplayUnconfirmedException &&
            !LegacySnapshotCleanup.HasUnconfirmedCleanup(error) && prepared.Backup is not null)
        {
            token.ThrowIfCancellationRequested();
            await using var recovered = await TryRecoverFinalReplayAsync(prepared, token, error).ConfigureAwait(false);
            if (recovered is not null)
            {
                var result = await recovered.Matcher.EvaluateNavigationAsync(recovered.Reader, window, maxEvidence: 0,
                    cancellationToken: token, completionProvider: complete, occurrenceAllowed: allowed, explain: true,
                    metadata: metadata, activeRoots: activeRoots, lineBreaks: lineBreaks).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                recovered.RequireConfirmedReplay(token);
                return result with { Evaluation = Finish(result.Evaluation, recovered) };
            }
            if (!prepared.BackupIsRequestedPage) throw;
            var backup = prepared.Backup!;
            var selected = window.IncludedRoots & validRoots;
            var isComplete = complete();
            token.ThrowIfCancellationRequested();
            if (!isComplete || (selected != 0 && !backup.Evaluation.Rules[System.Numerics.BitOperations.TrailingZeroCount(selected)].CountComplete))
                throw new LegacyEvidenceUnavailableException();
            var page = backup.Page.Select(hit => hit with { RuleIndexes = hit.RuleIndexes
                .Where(index => (prepared.LegacyRoots & (1UL << index)) == 0).ToArray() }).ToArray();
            return backup with { Evaluation = BackupResult(prepared), Page = page };
        }
        }
        catch (Exception error) { await prepared.DisposeAfterFailureAsync(error).ConfigureAwait(false); throw; }
    }

    private async Task<NavigationEvaluation> NavigateFallbackAsync(TextReader reader, NavigationWindow window, Func<bool> complete,
        Func<long, int, bool>? allowed, MetadataText? metadata, ulong activeRoots, ulong excluded,
        TextLineBreaks lineBreaks, CancellationToken token, NavigationEvaluation? backup = null)
    {
        var selected = window.IncludedRoots & validRoots;
        if ((selected != 0 && (selected & (selected - 1)) != 0) || (selected & excluded) != 0)
            throw new LegacyEvidenceUnavailableException();
        var ordinaryRoots = validRoots & ~excluded;
        var ordinary = backup ?? await original.EvaluateNavigationWithEvidenceRootsAsync(reader, window, false, 0, token,
            complete, allowed, true, metadata, activeRoots, lineBreaks, ordinaryRoots).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var isComplete = complete();
        token.ThrowIfCancellationRequested();
        if (!isComplete || (selected != 0 && !ordinary.Evaluation.Rules[System.Numerics.BitOperations.TrailingZeroCount(selected)].CountComplete))
            throw new LegacyEvidenceUnavailableException();
        var page = ordinary.Page.Select(hit => hit with
            { RuleIndexes = hit.RuleIndexes.Where(index => (ordinaryRoots & (1UL << index)) != 0).ToArray() }).ToArray();
        return ordinary with { Evaluation = Unavailable(ordinary.Evaluation, excluded, ordinary.EvidenceEligibleCount), Page = page };
    }

    // The row decisions came from the complete authenticated snapshot. On an output-pass
    // scratch failure, reuse them only after the reopened source has been fully confirmed.
    private static async Task<Prepared?> TryRecoverFinalReplayAsync(Prepared prepared, CancellationToken token, Exception originalFailure)
    {
        token.ThrowIfCancellationRequested();
        if (prepared.Snapshot is null || prepared.RecoverySource is not { } source || !source.CanReplayLegacyText)
            return null;
        token.ThrowIfCancellationRequested();
        var layout = prepared.Reader.LegacyByteLayout;
        try { await DisposeBeforeReportRecoveryAsync(prepared.DisposeAsync).ConfigureAwait(false); }
        catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
        { cleanup.Data["LegacySnapshotReadFailure"] = originalFailure; throw; }
        token.ThrowIfCancellationRequested();
        var replay = await source.OpenLegacyTextReplayAsync(token).ConfigureAwait(false);
        if (replay is null)
        {
            token.ThrowIfCancellationRequested();
            throw new LegacyTextReplayUnconfirmedException();
        }
        try
        {
            token.ThrowIfCancellationRequested();
            return new(new("", replay.Reader, layout), prepared.Matcher, prepared.LegacyRoots, prepared.Decisions,
                prepared.Explanations, prepared.Backup, prepared.BackupIsRequestedPage, prepared.SourceCharacters,
                ReplaySource: source, ReplaySession: replay);
        }
        catch (Exception error)
        {
            try { await replay.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
            { error.Data["ReadCleanupFailure"] = true; error.Data["LegacyReplayCleanup"] = cleanup; }
            throw;
        }
    }

    private static async Task DisposeBeforeReportRecoveryAsync(Func<ValueTask> dispose)
    {
        bool failed;
        using (var cleanup = LegacySnapshotCleanup.Observe())
        {
            try { await dispose().ConfigureAwait(false); }
            catch (Exception error) { cleanup.AttachTo(error); throw; }
            failed = cleanup.Failed;
        }
        if (!failed) return;
        LegacySnapshotCleanup.Report();
        throw new LegacySnapshotCleanupException(new IOException("临时正文未能确认关闭。"));
    }

    internal async Task<MatchEvaluation> StreamEvidenceAsync(TextReader reader, Action<long, int, ulong, string, int> observe,
        Func<bool> complete, Func<long, int, bool>? allowed, MetadataText? metadata, ulong activeRoots,
        TextLineBreaks lineBreaks, CancellationToken token, Action? reset = null,
        Action<ReadOnlyMemory<char>>? replaySource = null)
    {
        using var slot = await EnterAsync(token).ConfigureAwait(false);
        if (replaySource is not null && reset is null) throw new ArgumentException("报告正文重读需要重置暂存。");
        if ((perLineRoots & activeRoots) != 0)
            return await StreamPerLineEvidenceAsync(reader, observe, complete, allowed, metadata, activeRoots,
                lineBreaks, token, reset, replaySource).ConfigureAwait(false);
        return await StreamEvidenceCoreAsync(reader, observe, complete, allowed, metadata, activeRoots, lineBreaks,
            token, reset, replaySource).ConfigureAwait(false);
    }

    private async Task<MatchEvaluation> StreamEvidenceCoreAsync(TextReader reader, Action<long, int, ulong, string, int> observe,
        Func<bool> complete, Func<long, int, bool>? allowed, MetadataText? metadata, ulong activeRoots,
        TextLineBreaks lineBreaks, CancellationToken token, Action? reset = null,
        Action<ReadOnlyMemory<char>>? replaySource = null)
    {
        if (replaySource is not null && reset is null) throw new ArgumentException("报告正文重读需要重置暂存。");
        await using var prepared = await PrepareAsync(reader, false, complete, allowed, true, metadata, activeRoots, lineBreaks, token)
            .ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!prepared.Available) throw new LegacyEvidenceUnavailableException();
            var observerFailed = false;
            void Observe(long offset, int length, ulong roots, string block, int start)
            {
                try { observe(offset, length, roots, block, start); }
                catch { observerFailed = true; throw; }
            }
            MatchEvaluation result;
            try { result = await prepared.Matcher.EvaluateEvidenceStreamAsync(prepared.Reader, Observe, token, complete,
                allowed, metadata, activeRoots, lineBreaks).ConfigureAwait(false); }
            catch (IOException error) when (reset is not null && !observerFailed && prepared.ReplaySource is null &&
                error is not LegacyTextReplayUnconfirmedException && !LegacySnapshotCleanup.HasUnconfirmedCleanup(error) && prepared.Snapshot is not null)
            {
                await using var recovered = await TryRecoverFinalReplayAsync(prepared, token, error).ConfigureAwait(false);
                if (recovered is null) throw;
                reset(); token.ThrowIfCancellationRequested();
                using var replayReader = replaySource is null ? null : new LegacyReportReplayReader(recovered.Reader, chars =>
                {
                    try { replaySource(chars); }
                    catch { observerFailed = true; throw; }
                });
                result = await recovered.Matcher.EvaluateEvidenceStreamAsync((TextReader?)replayReader ?? recovered.Reader, Observe, token, complete,
                    allowed, metadata, activeRoots, lineBreaks).ConfigureAwait(false);
                recovered.RequireConfirmedReplay(token);
                return Finish(result, recovered);
            }
            token.ThrowIfCancellationRequested();
            prepared.RequireConfirmedReplay(token);
            return Finish(result, prepared);
        }
        catch (Exception error) { await prepared.DisposeAfterFailureAsync(error).ConfigureAwait(false); throw; }
    }

    internal async Task<MatchEvaluation> EvaluateAlternativeAsync(TextReader reader,
        Action<long, int, int, ulong, string, int> observe, CancellationToken token, Func<bool> complete,
        Func<long, int, bool>? allowed, MetadataText? metadata, ulong activeRoots, int maxEvidence, bool explain,
        bool preserveUnconfirmedLegacy = false, TextLineBreaks lineBreaks = default, Action? resetEvidence = null,
        Func<bool>? capturedSnapshotComplete = null, Action? confirmedPartialRows = null,
        Func<long?>? confirmedClosedLineRevision = null)
    {
        using var slot = await EnterAsync(token).ConfigureAwait(false);
        if (!preserveUnconfirmedLegacy && (perLineRoots & activeRoots) != 0)
            return await EvaluatePerLineAlternativeAsync(reader, observe, token, complete, allowed, metadata,
                activeRoots, maxEvidence, explain, lineBreaks, resetEvidence, confirmedClosedLineRevision,
                confirmedPartialRows).ConfigureAwait(false);
        if (preserveUnconfirmedLegacy)
        {
            var excluded = legacyRoots & activeRoots;
            var ordinary = new OrdinaryEvidence(observe, excluded);
            var ordinaryResult = await original.EvaluateAlternativeEvidenceAsync(reader, ordinary.Observe, token, complete,
                allowed, metadata, activeRoots, maxEvidence, explain, evidenceRoots: validRoots & ~excluded, lineBreaks: lineBreaks).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return Unavailable(ordinaryResult, excluded, ordinary.Count);
        }
        await using var prepared = await PrepareAsync(reader, false, complete, allowed, explain, metadata, activeRoots, lineBreaks, token,
            allowDisk: false, capturedSnapshotComplete: capturedSnapshotComplete).ConfigureAwait(false);
        var filtered = new OrdinaryEvidence(observe, prepared.Available ? 0UL : prepared.LegacyRoots);
        Func<bool> effectiveComplete = prepared.PartialRowsConfirmed ? () => false : complete;
        var result = await prepared.Matcher.EvaluateAlternativeEvidenceAsync(prepared.Reader, filtered.Observe, token, effectiveComplete,
            allowed, metadata, activeRoots, maxEvidence, explain,
            evidenceRoots: prepared.Available ? ulong.MaxValue : validRoots & ~prepared.LegacyRoots, lineBreaks: lineBreaks).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!prepared.Available) return Unavailable(result, prepared.LegacyRoots, filtered.Count);
        if (prepared.PartialRowsConfirmed && capturedSnapshotComplete?.Invoke() != true)
            throw new IOException("提取内容或文件身份无法确认，请重新检查。");
        var finished = Finish(result, prepared);
        if (prepared.PartialRowsConfirmed) confirmedPartialRows?.Invoke();
        return finished;
    }

    private async Task<Prepared> PrepareAsync(TextReader reader, bool complete, Func<bool>? completionProvider,
        Func<long, int, bool>? allowed, bool explain, MetadataText? metadata, ulong activeRoots, TextLineBreaks lineBreaks, CancellationToken token,
        int fallbackEvidence = 0, NavigationWindow? fallbackWindow = null, bool allowDisk = true,
        Func<bool>? capturedSnapshotComplete = null)
    {
        var byteLayout = (reader as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;
        var immutable = (reader as IImmutableContentReader)?.ImmutableContent;
        var captured = immutable is not null
            ? (Text: await VerifyImmutableAsync(reader, immutable, token).ConfigureAwait(false), AtEnd: true)
            : await LegacyTextSnapshot.CapturePrefixAsync(reader, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var activeLegacy = legacyRoots & activeRoots;
        Prepared Fallback() => new(new(captured.Text, captured.AtEnd ? null : reader, byteLayout), original, activeLegacy, null, null);
        if (!captured.AtEnd && allowDisk && (reader as IEncryptedSnapshotEligible)?.AllowEncryptedSnapshot == true)
            return await PrepareDiskAsync(captured.Text, reader, byteLayout, complete, completionProvider, allowed, explain, metadata,
                activeRoots, activeLegacy, lineBreaks, token, fallbackEvidence, fallbackWindow).ConfigureAwait(false) ?? Fallback();
        if (!captured.AtEnd && allowDisk && reader is ILegacyTextReplaySource replaySource)
            return await PrepareWithoutScratchAsync(captured.Text, reader, replaySource, byteLayout, complete, completionProvider,
                allowed, explain, metadata, activeRoots, activeLegacy, lineBreaks, token, fallbackEvidence, fallbackWindow).ConfigureAwait(false);
        if (!captured.AtEnd) return Fallback();
        var sourceComplete = completionProvider?.Invoke() ?? complete;
        token.ThrowIfCancellationRequested();
        // A partial original is eligible only when the complete extracted stream is
        // explicitly confirmed and can be replayed immutably. Unknown row decisions
        // still fall back instead of being treated as false or true.
        if (!sourceComplete && (immutable is null || capturedSnapshotComplete?.Invoke() != true)) return Fallback();
        var selectedInputs = inputs.ToArray();
        var decisions = new MatchDecision?[inputs.Length];
        var needsCompilation = false;
        foreach (var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            if ((activeLegacy & (1UL << plan.Body)) == 0) continue;
            var rowDecisions = await plan.Matcher.EvaluateSnapshotRowsAsync(
                () => new LegacyReplayReader(captured.Text, null, byteLayout), sourceComplete, metadata, allowed, lineBreaks, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (rowDecisions is null || rowDecisions.Any(value => value == MatchDecision.Undetermined)) return Fallback();
            var rows = rowDecisions.Select(value => value == MatchDecision.Matched).ToArray();
            decisions[plan.Body] = (plan.Condition.RequireAll ? rows.All(value => value) : rows.Any(value => value))
                ? MatchDecision.Matched : MatchDecision.NotMatched;
            if (rows.All(value => value)) continue;
            needsCompilation = true;
            var children = plan.Condition.Children.Where((_, index) => rows[index]).ToArray();
            selectedInputs[plan.Body] = selectedInputs[plan.Body] with { Condition = RuleTemplates.ToEngine(Ordinary(plan.Condition, children), allowExpandedLegacy) };
        }
        ConditionEvaluation[]? explanations = null;
        if (explain)
        {
            using var body = new LegacyReplayReader(captured.Text, null, byteLayout);
            var basis = await original.EvaluateAsync(body, sourceComplete, 0, token, occurrenceAllowed: allowed, explain: true,
                metadata: metadata, activeRoots: activeRoots, lineBreaks: lineBreaks).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (plans.Any(plan => decisions[plan.Body] is { } decision && decision != basis.Rules[plan.Body].Decision)) return Fallback();
            explanations = basis.Explanations;
        }
        token.ThrowIfCancellationRequested();
        if (!sourceComplete && capturedSnapshotComplete?.Invoke() != true) return Fallback();
        var matcher = needsCompilation ? CompiledCondition.CompileMany(selectedInputs, requireAll, LineEvidenceScratch.Open, token, allowExpandedLegacy) : original;
        token.ThrowIfCancellationRequested();
        if (!sourceComplete && capturedSnapshotComplete?.Invoke() != true) return Fallback();
        return new(new(captured.Text, null, byteLayout), matcher, activeLegacy, decisions, explanations,
            PartialRowsConfirmed: !sourceComplete);
    }

    private async Task<Prepared?> PrepareDiskAsync(string prefix, TextReader source, LegacyTextByteLayout byteLayout,
        bool complete, Func<bool>? completionProvider, Func<long, int, bool>? allowed, bool explain, MetadataText? metadata,
        ulong activeRoots, ulong activeLegacy, TextLineBreaks lineBreaks, CancellationToken token,
        int fallbackEvidence, NavigationWindow? requestedWindow)
    {
        LegacyEncryptedSnapshot snapshot;
        try { snapshot = openSnapshot(); }
        catch (Exception error) when ((IsScratchFailure(error) || error is ArgumentException) && !LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
        {
            token.ThrowIfCancellationRequested();
            return source is ILegacyTextReplaySource replaySource
                ? await PrepareWithoutScratchAsync(prefix, source, replaySource, byteLayout, complete, completionProvider, allowed,
                    explain, metadata, activeRoots, activeLegacy, lineBreaks, token, fallbackEvidence, requestedWindow).ConfigureAwait(false)
                : null;
        }
        using var replay = new LegacyReplayReader(prefix, source, byteLayout);
        using var tee = new LegacySnapshotTeeReader(replay, snapshot);
        var selected = requestedWindow is null ? 0UL : requestedWindow.IncludedRoots & validRoots;
        var requestedOrdinary = requestedWindow is not null && (selected == 0 || (selected & (selected - 1)) == 0) &&
            (selected & activeLegacy) == 0;
        var ordinaryRoots = validRoots & ~activeLegacy;
        var window = requestedOrdinary ? requestedWindow! :
            new NavigationWindow(new(long.MaxValue - 1, 1), false, 1, IncludedRoots: ordinaryRoots);
        NavigationEvaluation backup;
        long recordedCharacters;
        LegacyEncryptedSnapshot? sealedSnapshot;
        try
        {
            backup = await original.EvaluateNavigationWithEvidenceRootsAsync(tee, window, complete, fallbackEvidence, token,
                completionProvider, allowed, explain, metadata, activeRoots, lineBreaks, ordinaryRoots).ConfigureAwait(false);
            recordedCharacters = tee.CharactersRead;
            sealedSnapshot = await tee.FinishAsync(completionProvider?.Invoke() ?? complete, token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            tee.Dispose();
            if (tee.CleanupFailed) LegacySnapshotCleanup.MarkFailure(error);
            throw;
        }
        Prepared Fallback() => new(new("", null, byteLayout), original, activeLegacy, null, null,
            backup, requestedOrdinary, recordedCharacters);
        if (sealedSnapshot is null)
        {
            token.ThrowIfCancellationRequested();
            if (tee.CleanupFailed) return Fallback();
            if (source is ILegacyTextReplaySource { CanReplayLegacyText: true } reopen)
                return await PrepareReplayedAsync(reopen, byteLayout, metadata, allowed, explain, activeRoots, activeLegacy,
                    lineBreaks, token, backup, requestedOrdinary, recordedCharacters).ConfigureAwait(false) ?? Fallback();
            return Fallback();
        }
        var unreportedCleanup = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var selectedInputs = inputs.ToArray();
            var decisions = new MatchDecision?[inputs.Length];
            var needsCompilation = false;
            foreach (var plan in plans)
            {
                token.ThrowIfCancellationRequested();
                if ((activeLegacy & (1UL << plan.Body)) == 0) continue;
                var rows = await plan.Matcher.SelectMatchedRowsAsync(() => sealedSnapshot.OpenReader(byteLayout), metadata,
                    allowed, lineBreaks, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (rows is null) { ReleaseFailedSnapshot(); return Fallback(); }
                decisions[plan.Body] = (plan.Condition.RequireAll ? rows.All(value => value) : rows.Any(value => value))
                    ? MatchDecision.Matched : MatchDecision.NotMatched;
                if (rows.All(value => value)) continue;
                needsCompilation = true;
                selectedInputs[plan.Body] = selectedInputs[plan.Body] with
                    { Condition = RuleTemplates.ToEngine(Ordinary(plan.Condition, plan.Condition.Children.Where((_, index) => rows[index]).ToArray()), allowExpandedLegacy) };
            }
            ConditionEvaluation[]? explanations = null;
            if (explain)
            {
                explanations = backup.Evaluation.Explanations;
                if (plans.Any(plan => decisions[plan.Body] is { } decision && decision != backup.Evaluation.Rules[plan.Body].Decision))
                { ReleaseFailedSnapshot(); return Fallback(); }
            }
            token.ThrowIfCancellationRequested();
            var matcher = needsCompilation ? CompiledCondition.CompileMany(selectedInputs, requireAll, LineEvidenceScratch.Open, token, allowExpandedLegacy) : original;
            token.ThrowIfCancellationRequested();
            var diskReader = sealedSnapshot.OpenReader(byteLayout);
            return new(new("", diskReader, byteLayout), matcher, activeLegacy, decisions, explanations,
                backup, requestedOrdinary, recordedCharacters, sealedSnapshot, diskReader,
                RecoverySource: source as ILegacyTextReplaySource);
        }
        catch (Exception error) when (IsScratchFailure(error) && !unreportedCleanup && !LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
        {
            if (!ReleaseFailedSnapshot()) return Fallback();
            token.ThrowIfCancellationRequested();
            if (source is ILegacyTextReplaySource { CanReplayLegacyText: true } reopen)
                return await PrepareReplayedAsync(reopen, byteLayout, metadata, allowed, explain, activeRoots, activeLegacy,
                    lineBreaks, token, backup, requestedOrdinary, recordedCharacters).ConfigureAwait(false) ?? Fallback();
            return Fallback();
        }
        catch (Exception error)
        {
            ReleaseFailedSnapshot(originalFailure: error);
            throw;
        }

        bool ReleaseFailedSnapshot(Exception? originalFailure = null)
        {
            var cleaned = true;
            try { sealedSnapshot.Dispose(); }
            catch (Exception cleanup) when (IsScratchFailure(cleanup))
            {
                cleaned = false;
                var observed = LegacySnapshotCleanup.Report();
                if (originalFailure is not null)
                {
                    LegacySnapshotCleanup.MarkFailure(originalFailure);
                    originalFailure.Data["LegacySnapshotCleanup"] = cleanup;
                }
                if (originalFailure is null && token.IsCancellationRequested)
                {
                    var cancellation = new OperationCanceledException(token);
                    LegacySnapshotCleanup.MarkFailure(cancellation);
                    throw cancellation;
                }
                if (!observed && originalFailure is null)
                {
                    unreportedCleanup = true;
                    throw new LegacySnapshotCleanupException(cleanup);
                }
            }
            if (originalFailure is null) token.ThrowIfCancellationRequested();
            return cleaned;
        }
    }

    private async Task<Prepared> PrepareWithoutScratchAsync(string prefix, TextReader source, ILegacyTextReplaySource reopen,
        LegacyTextByteLayout byteLayout, bool complete, Func<bool>? completionProvider, Func<long, int, bool>? allowed,
        bool explain, MetadataText? metadata, ulong activeRoots, ulong activeLegacy, TextLineBreaks lineBreaks,
        CancellationToken token, int fallbackEvidence, NavigationWindow? requestedWindow)
    {
        using var originalReader = new LegacyReplayReader(prefix, source, byteLayout);
        var selected = requestedWindow is null ? 0UL : requestedWindow.IncludedRoots & validRoots;
        var requestedOrdinary = requestedWindow is not null && (selected == 0 || (selected & (selected - 1)) == 0) &&
            (selected & activeLegacy) == 0;
        var ordinaryRoots = validRoots & ~activeLegacy;
        var window = requestedOrdinary ? requestedWindow! :
            new NavigationWindow(new(long.MaxValue - 1, 1), false, 1, IncludedRoots: ordinaryRoots);
        var backup = await original.EvaluateNavigationWithEvidenceRootsAsync(originalReader, window, complete, fallbackEvidence, token,
            completionProvider, allowed, explain, metadata, activeRoots, lineBreaks, ordinaryRoots).ConfigureAwait(false);
        var recordedCharacters = originalReader.CharactersRead;
        token.ThrowIfCancellationRequested();
        if (reopen.CanReplayLegacyText && (completionProvider?.Invoke() ?? complete))
        {
            token.ThrowIfCancellationRequested();
            var prepared = await PrepareReplayedAsync(reopen, byteLayout, metadata, allowed, explain, activeRoots, activeLegacy,
                lineBreaks, token, backup, requestedOrdinary, recordedCharacters).ConfigureAwait(false);
            if (prepared is not null) return prepared;
        }
        token.ThrowIfCancellationRequested();
        return new(new("", null, byteLayout), original, activeLegacy, null, null, backup, requestedOrdinary, recordedCharacters);
    }

    private async Task<Prepared?> PrepareReplayedAsync(ILegacyTextReplaySource source, LegacyTextByteLayout byteLayout,
        MetadataText? metadata, Func<long, int, bool>? allowed, bool explain, ulong activeRoots, ulong activeLegacy,
        TextLineBreaks lineBreaks, CancellationToken token, NavigationEvaluation backup, bool requestedOrdinary, long recordedCharacters)
    {
        var selectedInputs = inputs.ToArray();
        var decisions = new MatchDecision?[inputs.Length];
        var needsCompilation = false;
        foreach (var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            if ((activeLegacy & (1UL << plan.Body)) == 0) continue;
            var rows = await plan.Matcher.SelectMatchedRowsAsync(source, metadata, allowed, lineBreaks, token).ConfigureAwait(false);
            if (rows is null) return null;
            decisions[plan.Body] = (plan.Condition.RequireAll ? rows.All(value => value) : rows.Any(value => value))
                ? MatchDecision.Matched : MatchDecision.NotMatched;
            if (rows.All(value => value)) continue;
            needsCompilation = true;
            selectedInputs[plan.Body] = selectedInputs[plan.Body] with
                { Condition = RuleTemplates.ToEngine(Ordinary(plan.Condition, plan.Condition.Children.Where((_, index) => rows[index]).ToArray()), allowExpandedLegacy) };
        }
        if (explain && plans.Any(plan => decisions[plan.Body] is { } decision && decision != backup.Evaluation.Rules[plan.Body].Decision)) return null;
        token.ThrowIfCancellationRequested();
        var matcher = needsCompilation ? CompiledCondition.CompileMany(selectedInputs, requireAll, LineEvidenceScratch.Open, token, allowExpandedLegacy) : original;
        var replay = await source.OpenLegacyTextReplayAsync(token).ConfigureAwait(false);
        if (replay is null)
        {
            token.ThrowIfCancellationRequested();
            throw new LegacyTextReplayUnconfirmedException();
        }
        try
        {
            token.ThrowIfCancellationRequested();
            return new(new("", replay.Reader, byteLayout), matcher, activeLegacy, decisions,
                explain ? backup.Evaluation.Explanations : null, backup, requestedOrdinary, recordedCharacters,
                ReplaySource: source, ReplaySession: replay);
        }
        catch
        {
            await replay.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static bool IsScratchFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        System.Security.SecurityException or System.Security.Cryptography.CryptographicException;

    private static async Task<string> VerifyImmutableAsync(TextReader reader, string content, CancellationToken token)
    {
        var buffer = new char[8192];
        var offset = 0;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (read == 0) break;
                if (read > content.Length - offset || !buffer.AsSpan(0, read).SequenceEqual(content.AsSpan(offset, read)))
                    throw new IOException("文档内容在读取时发生变化，请重新检查。");
                offset += read;
            }
            if (offset != content.Length) throw new IOException("文档内容在读取时发生变化，请重新检查。");
            return content;
        }
        finally { Array.Clear(buffer); }
    }

    private MatchEvaluation Finish(MatchEvaluation result, Prepared prepared)
    {
        var rules = result.Rules.Select((rule, index) => prepared.Decisions![index] is { } decision ? rule with { Decision = decision } : rule).ToArray();
        return result with { Rules = rules, Decision = CompiledRuleMatcher.Combine(rules.Select(rule => rule.Decision), requireAll),
            Explanations = prepared.Explanations ?? result.Explanations };
    }

    private static MatchEvaluation Unavailable(MatchEvaluation result, ulong roots, long ordinaryCount)
    {
        int[] Keep(int[] indexes) => indexes.Where(index => (roots & (1UL << index)) == 0).ToArray();
        var hits = result.Occurrences.Select(hit => hit with { RuleIndexes = Keep(hit.RuleIndexes) }).Where(hit => hit.RuleIndexes.Length != 0).ToArray();
        var metadata = result.MetadataOccurrences.Select(hit => hit with { RuleIndexes = Keep(hit.RuleIndexes) }).Where(hit => hit.RuleIndexes.Length != 0).ToArray();
        return result with
        {
            Count = ordinaryCount, CountComplete = false, Occurrences = hits, MetadataOccurrences = metadata,
            MetadataSources = result.MetadataSources,
            Rules = result.Rules.Select((rule, index) => (roots & (1UL << index)) == 0 ? rule : rule with { Count = 0, CountComplete = false }).ToArray()
        };
    }

    private static MatchEvaluation BackupResult(Prepared prepared)
    {
        var backup = prepared.Backup ?? throw new InvalidOperationException("缺少扫描回退结果。");
        return Unavailable(backup.Evaluation, prepared.LegacyRoots, backup.EvidenceEligibleCount);
    }

    private sealed record Prepared(LegacyReplayReader Reader, CompiledCondition Matcher, ulong LegacyRoots,
        MatchDecision?[]? Decisions, ConditionEvaluation[]? Explanations, NavigationEvaluation? Backup = null,
        bool BackupIsRequestedPage = false, long? SourceCharacters = null,
        LegacyEncryptedSnapshot? Snapshot = null, TextReader? SnapshotReader = null,
        ILegacyTextReplaySource? ReplaySource = null, ContentReadSession? ReplaySession = null,
        ILegacyTextReplaySource? RecoverySource = null, bool PartialRowsConfirmed = false) : IAsyncDisposable
    {
        private int disposed;
        internal bool Available => Decisions is not null;
        internal void RequireConfirmedReplay(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var confirmed = ReplaySource is null || ReplaySession is not null && ReplaySource.ConfirmLegacyTextReplay(ReplaySession);
            token.ThrowIfCancellationRequested();
            if (!confirmed) throw new LegacyTextReplayUnconfirmedException();
        }
        internal async Task DisposeAfterFailureAsync(Exception error)
        {
            try { await DisposeAsync().ConfigureAwait(false); }
            catch (LegacySnapshotCleanupException) { LegacySnapshotCleanup.MarkFailure(error); }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
            { error.Data["ReadCleanupFailure"] = true; error.Data["LegacyReplayCleanup"] = cleanup; }
        }
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { Reader.Dispose(); }
            finally
            {
                try { SnapshotReader?.Dispose(); }
                finally
                {
                    try { Snapshot?.Dispose(); }
                    catch (Exception error) when (IsScratchFailure(error))
                    {
                        if (!LegacySnapshotCleanup.Report()) throw new LegacySnapshotCleanupException(error);
                    }
                    finally { if (ReplaySession is not null) await ReplaySession.DisposeAsync().ConfigureAwait(false); }
                }
            }
        }
    }

    private sealed class OrdinaryEvidence(Action<long, int, int, ulong, string, int> observe, ulong excluded)
    {
        private long lastOffset = -1;
        private readonly HashSet<int> lengths = [];
        internal long Count { get; private set; }
        internal void Observe(long offset, int length, int word, ulong roots, string block, int start)
        {
            roots &= ~excluded;
            if (roots == 0) return;
            if (offset < lastOffset) throw new InvalidDataException("匹配位置顺序无法确认。");
            if (offset != lastOffset) { lastOffset = offset; lengths.Clear(); }
            if (lengths.Add(length)) Count = checked(Count + 1);
            observe(offset, length, word, roots, block, start);
        }
    }

    internal static async Task<IDisposable> EnterAsync(CancellationToken token)
    {
        var wait = SnapshotSlots.WaitAsync(token);
        using (wait.IsCompleted ? null : LegacyReplayProgress.EnterWait())
            await wait.ConfigureAwait(false);
        return new Slot();
    }
    private sealed class Slot : IDisposable { public void Dispose() => SnapshotSlots.Release(); }
}
