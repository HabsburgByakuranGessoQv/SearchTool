using Search.Engine;

namespace Search.Application;

internal sealed partial class LegacyBodyMatcher
{
    private sealed record PerLinePreparation(LegacySharedReplay? Shared, NavigationEvaluation Backup, bool RequestedPage, long Characters);

    private async Task<PerLinePreparation> PreparePerLineAsync(TextReader reader, bool complete, Func<bool>? sourceComplete,
        Func<long, int, bool>? allowed, bool explain, MetadataText? metadata, ulong activeRoots, TextLineBreaks lineBreaks,
        int fallbackEvidence, NavigationWindow? requested, CancellationToken token)
    {
        var excluded = legacyRoots & activeRoots;
        var ordinaryRoots = validRoots & ~excluded;
        var selected = requested?.IncludedRoots & validRoots;
        var requestedOrdinary = requested is not null && selected is { } mask &&
            (mask == 0 || (mask & (mask - 1)) == 0) && (mask & excluded) == 0;
        var window = requestedOrdinary ? requested! :
            new NavigationWindow(new(long.MaxValue - 1, 1), false, 1, IncludedRoots: ordinaryRoots);
        if ((reader as IImmutableContentReader)?.ImmutableContent is { } immutable)
        {
            var layout = (reader as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;
            await VerifyImmutableAsync(reader, immutable, token).ConfigureAwait(false);
            var confirmed = sourceComplete?.Invoke() ?? complete;
            token.ThrowIfCancellationRequested();
            using var replay = new LegacyReplayReader(immutable, null, layout);
            var backup = await original.EvaluateNavigationWithEvidenceRootsAsync(replay, window,
                confirmed, fallbackEvidence, token, () => confirmed, allowed, explain, metadata, activeRoots, lineBreaks,
                ordinaryRoots).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(confirmed ? LegacySharedReplay.FromImmutable(immutable, layout,
                (reader as IEncryptedSnapshotEligible)?.AllowEncryptedSnapshot == true) : null,
                backup, requestedOrdinary, immutable.Length);
        }
        if ((reader as IEncryptedSnapshotEligible)?.AllowEncryptedSnapshot != true)
        {
            var layout = (reader as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;
            var prefix = await LegacyTextSnapshot.CapturePrefixAsync(reader, token).ConfigureAwait(false);
            using var replay = new LegacyReplayReader(prefix.Text, prefix.AtEnd ? null : reader, layout);
            var backup = await original.EvaluateNavigationWithEvidenceRootsAsync(replay, window,
                complete, fallbackEvidence, token, sourceComplete, allowed, explain, metadata, activeRoots, lineBreaks,
                ordinaryRoots).ConfigureAwait(false);
            var confirmed = sourceComplete?.Invoke() ?? complete;
            token.ThrowIfCancellationRequested();
            var shared = !confirmed ? null : prefix.AtEnd ? LegacySharedReplay.FromImmutable(prefix.Text, layout) :
                reader is ILegacyTextReplaySource { CanReplayLegacyText: true } replaySource
                    ? LegacySharedReplay.FromReplay(replaySource, layout, replay.CharactersRead) : null;
            return new(shared,
                backup, requestedOrdinary, replay.CharactersRead);
        }
        LegacyEncryptedSnapshot? snapshot = null;
        if ((reader as IEncryptedSnapshotEligible)?.AllowEncryptedSnapshot == true)
        {
            try { snapshot = openSnapshot(); }
            catch (Exception error) when ((IsScratchFailure(error) || error is ArgumentException) && !LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
            { token.ThrowIfCancellationRequested(); }
        }
        using var counted = new LegacyReplayReader("", reader);
        using var tee = snapshot is null ? null : new LegacySnapshotTeeReader(counted, snapshot);
        try
        {
            var backup = await original.EvaluateNavigationWithEvidenceRootsAsync((TextReader?)tee ?? counted, window,
                complete, fallbackEvidence, token, sourceComplete, allowed, explain, metadata, activeRoots, lineBreaks,
                ordinaryRoots).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (tee is null)
            {
                var isComplete = sourceComplete?.Invoke() ?? complete;
                token.ThrowIfCancellationRequested();
                var recovered = isComplete && reader is ILegacyTextReplaySource { CanReplayLegacyText: true } source
                    ? LegacySharedReplay.FromReplay(source, (reader as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None,
                        counted.CharactersRead) : null;
                return new(recovered, backup, requestedOrdinary, counted.CharactersRead);
            }
            var confirmed = await tee.FinishAsync(sourceComplete?.Invoke() ?? complete, token).ConfigureAwait(false);
            if (confirmed is null)
            {
                var isComplete = sourceComplete?.Invoke() ?? complete;
                token.ThrowIfCancellationRequested();
                if (tee.CleanupFailed) return new(null, backup, requestedOrdinary, counted.CharactersRead);
                var recovered = isComplete && reader is ILegacyTextReplaySource { CanReplayLegacyText: true } source
                    ? LegacySharedReplay.FromReplay(source, tee.LegacyByteLayout, counted.CharactersRead) : null;
                return new(recovered, backup, requestedOrdinary, counted.CharactersRead);
            }
            try
            {
                token.ThrowIfCancellationRequested();
                return new(LegacySharedReplay.FromConfirmed(confirmed, tee.LegacyByteLayout, tee.CharactersRead), backup, requestedOrdinary, counted.CharactersRead);
            }
            catch (Exception error)
            {
                try { confirmed.Dispose(); }
                catch (Exception cleanup) when (IsScratchFailure(cleanup))
                { LegacySnapshotCleanup.AttachFailure(error, cleanup); }
                throw;
            }
        }
        catch (Exception error)
        {
            tee?.Dispose();
            if (tee?.CleanupFailed == true) LegacySnapshotCleanup.MarkFailure(error);
            throw;
        }
    }

    private LegacyMixedLinePlan[] PerLinePlans(ulong activeRoots) => plans
        .Where(plan => plan.Condition.BodyLineByLine && (activeRoots & (1UL << plan.Body)) != 0)
        .Select(plan => new LegacyMixedLinePlan(plan.Body, plan.Matcher, plan.Condition.RequireAll, plan.Condition.BodyLines)).ToArray();

    private Task<MatchEvaluation> OrdinaryPerLineEvidenceAsync(TextReader reader,
        Action<long, int, ulong, string, int> observe, ulong roots, MetadataText? metadata,
        Func<long, int, bool>? allowed, TextLineBreaks lineBreaks, CancellationToken token) =>
        (legacyRoots & roots) != 0
            ? StreamEvidenceCoreAsync(reader, observe, () => true, allowed, metadata, roots, lineBreaks, token)
            : original.EvaluateEvidenceStreamAsync(reader, observe, token, () => true, allowed, metadata, roots, lineBreaks);

    private Task<MatchEvaluation> OrdinaryPerLineTermEvidenceAsync(TextReader reader,
        Action<long, int, ulong, string, int> position, Action<long, int, ConfiguredMatchTerm, ulong, string, int> term,
        ulong roots, MetadataText? metadata, Func<long, int, bool>? allowed, TextLineBreaks lineBreaks, CancellationToken token) =>
        (legacyRoots & roots) != 0
            ? StreamTermEvidenceCoreAsync(reader, position, term, () => true, allowed, metadata, roots, lineBreaks, token)
            : original.EvaluateTermEvidenceAsync(reader, position, term, token, () => true, allowed, metadata, roots, lineBreaks);

    private async Task<MatchEvaluation> EvaluatePerLineAlternativeAsync(TextReader reader,
        Action<long, int, int, ulong, string, int> observe, CancellationToken token, Func<bool> complete,
        Func<long, int, bool>? allowed, MetadataText? metadata, ulong activeRoots, int maxEvidence, bool explain,
        TextLineBreaks lineBreaks, Action? resetEvidence, Func<long?>? confirmedClosedLineRevision = null,
        Action? confirmedPartialRows = null)
    {
        // Optional, narrowly proven partial cell lines are separate from the
        // whole-source completion predicate and never upgrade count completeness.
        var partialRevision = !complete() ? confirmedClosedLineRevision?.Invoke() : null;
        var partial = partialRevision is > 0;
        bool ConfirmPartial() => partial && confirmedClosedLineRevision!() == partialRevision;
        var layout = (reader as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;
        var immutable = (reader as IImmutableContentReader)?.ImmutableContent;
        string prefix;
        bool atEnd;
        LegacySharedReplay? captured;
        if (immutable is not null)
        {
            captured = await LegacySharedReplay.CaptureAsync(reader, () => complete() || ConfirmPartial(), token).ConfigureAwait(false);
            prefix = immutable; atEnd = true;
        }
        else
        {
            (prefix, atEnd) = await LegacyTextSnapshot.CapturePrefixAsync(reader, token).ConfigureAwait(false);
            captured = atEnd && complete() ? LegacySharedReplay.FromImmutable(prefix, layout,
                (reader as IEncryptedSnapshotEligible)?.AllowEncryptedSnapshot == true) : null;
        }
        if (!atEnd && resetEvidence is not null && (reader as IEncryptedSnapshotEligible)?.AllowEncryptedSnapshot == true)
        {
            LegacyEncryptedSnapshot? snapshot = null;
            try { snapshot = openSnapshot(); }
            catch (Exception error) when ((IsScratchFailure(error) || error is ArgumentException) && !LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
            { token.ThrowIfCancellationRequested(); }
            if (snapshot is not null)
                return await EvaluateLargePerLineAlternativeAsync(reader, prefix, layout, snapshot, observe, resetEvidence,
                    token, complete, allowed, metadata, activeRoots, maxEvidence, explain, lineBreaks).ConfigureAwait(false);
        }
        if (!atEnd && resetEvidence is not null && reader is ILegacyTextReplaySource replaySource)
            return await EvaluateReplayedPerLineAlternativeAsync(reader, replaySource, prefix, layout, observe, resetEvidence,
                token, complete, allowed, metadata, activeRoots, maxEvidence, explain, lineBreaks).ConfigureAwait(false);
        using var shared = captured;
        async Task<MatchEvaluation> FallbackAsync()
        {
            using var fallbackReader = new LegacyReplayReader(prefix, atEnd ? null : reader, layout);
            var excluded = legacyRoots & activeRoots;
            var ordinary = new OrdinaryEvidence(observe, excluded);
            var result = await original.EvaluateAlternativeEvidenceAsync(fallbackReader, ordinary.Observe, token, complete,
                allowed, metadata, activeRoots, maxEvidence, explain, evidenceRoots: validRoots & ~excluded,
                lineBreaks: lineBreaks).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return Unavailable(result, excluded, ordinary.Count);
        }
        if (shared is null) return await FallbackAsync().ConfigureAwait(false);
        var emitted = false;
        try
        {
            var result = await LegacyMixedLineMatcher.StreamTermEvidenceAsync(shared, original, PerLinePlans(activeRoots), inputs.Length,
                activeRoots, requireAll, metadata, allowed, lineBreaks,
                (body, position, roots, cancellation) => OrdinaryPerLineEvidenceAsync(body, position, roots, metadata, allowed, lineBreaks, cancellation),
                (body, position, term, roots, cancellation) => OrdinaryPerLineTermEvidenceAsync(body, position, term, roots, metadata, allowed, lineBreaks, cancellation),
                (_, _, _, _, _) => { },
                (offset, length, term, roots, block, start) =>
                { emitted = true; observe(offset, length, term.Slot, roots, block, start); },
                token, maximumEvidence: maxEvidence, explain: explain,
                confirmedClosedLineRevision: partial ? confirmedClosedLineRevision : null).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var confirmed = result is not null && (partial ? ConfirmPartial() : complete());
            token.ThrowIfCancellationRequested();
            if (confirmed)
            {
                if (partial) confirmedPartialRows?.Invoke();
                return result!;
            }
            if (emitted) throw new LegacyEvidenceUnavailableException();
        }
        catch (Exception error) when (!emitted && IsScratchFailure(error) && error is not LegacyTextReplayUnconfirmedException &&
            !LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
        { token.ThrowIfCancellationRequested(); }
        return await FallbackAsync().ConfigureAwait(false);
    }

    private async Task<MatchEvaluation> EvaluateReplayedPerLineAlternativeAsync(TextReader reader, ILegacyTextReplaySource source,
        string prefix, LegacyTextByteLayout layout, Action<long, int, int, ulong, string, int> observe, Action resetEvidence,
        CancellationToken token, Func<bool> complete, Func<long, int, bool>? allowed, MetadataText? metadata,
        ulong activeRoots, int maxEvidence, bool explain, TextLineBreaks lineBreaks)
    {
        using var originalReader = new LegacyReplayReader(prefix, reader, layout);
        var excluded = legacyRoots & activeRoots;
        var ordinary = new OrdinaryEvidence(observe, excluded);
        var backup = await original.EvaluateAlternativeEvidenceAsync(originalReader, ordinary.Observe, token, complete,
            allowed, metadata, activeRoots, maxEvidence, explain, evidenceRoots: validRoots & ~excluded,
            lineBreaks: lineBreaks).ConfigureAwait(false);
        var sourceConfirmed = complete();
        token.ThrowIfCancellationRequested();
        if (!sourceConfirmed || !source.CanReplayLegacyText) return Unavailable(backup, excluded, ordinary.Count);
        using var shared = LegacySharedReplay.FromReplay(source, layout, originalReader.CharactersRead);
        resetEvidence();
        token.ThrowIfCancellationRequested();
        var result = await LegacyMixedLineMatcher.StreamTermEvidenceAsync(shared, original, PerLinePlans(activeRoots), inputs.Length,
            activeRoots, requireAll, metadata, allowed, lineBreaks,
            (body, position, roots, cancellation) => OrdinaryPerLineEvidenceAsync(body, position, roots, metadata, allowed, lineBreaks, cancellation),
            (body, position, term, roots, cancellation) => OrdinaryPerLineTermEvidenceAsync(body, position, term, roots, metadata, allowed, lineBreaks, cancellation),
            (_, _, _, _, _) => { }, (offset, length, term, roots, block, start) => observe(offset, length, term.Slot, roots, block, start),
            token, maximumEvidence: maxEvidence, explain: explain).ConfigureAwait(false);
        sourceConfirmed = result is not null && complete();
        token.ThrowIfCancellationRequested();
        return sourceConfirmed ? result! : throw new LegacyEvidenceUnavailableException();
    }

    private async Task<MatchEvaluation> EvaluateLargePerLineAlternativeAsync(TextReader reader, string prefix,
        LegacyTextByteLayout layout, LegacyEncryptedSnapshot snapshot, Action<long, int, int, ulong, string, int> observe,
        Action resetEvidence, CancellationToken token, Func<bool> complete, Func<long, int, bool>? allowed,
        MetadataText? metadata, ulong activeRoots, int maxEvidence, bool explain, TextLineBreaks lineBreaks)
    {
        using var originalReader = new LegacyReplayReader(prefix, reader, layout);
        using var tee = new LegacySnapshotTeeReader(originalReader, snapshot);
        var excluded = legacyRoots & activeRoots;
        var ordinary = new OrdinaryEvidence(observe, excluded);
        try
        {
            var backup = await original.EvaluateAlternativeEvidenceAsync(tee, ordinary.Observe, token, complete,
                allowed, metadata, activeRoots, maxEvidence, explain, evidenceRoots: validRoots & ~excluded,
                lineBreaks: lineBreaks).ConfigureAwait(false);
            var confirmed = await tee.FinishAsync(complete(), token).ConfigureAwait(false);
            LegacySharedReplay shared;
            if (confirmed is null)
            {
                var originalComplete = complete();
                token.ThrowIfCancellationRequested();
                if (tee.CleanupFailed) return Unavailable(backup, excluded, ordinary.Count);
                if (!originalComplete || reader is not ILegacyTextReplaySource { CanReplayLegacyText: true } source)
                    return Unavailable(backup, excluded, ordinary.Count);
                shared = LegacySharedReplay.FromReplay(source, layout, tee.CharactersRead);
            }
            else
            {
                try { shared = LegacySharedReplay.FromConfirmed(confirmed, layout, tee.CharactersRead); }
                catch (Exception error)
                {
                    try { confirmed.Dispose(); }
                    catch (Exception cleanup) when (IsScratchFailure(cleanup))
                    { LegacySnapshotCleanup.AttachFailure(error, cleanup); }
                    throw;
                }
            }
            using var sharedLifetime = shared;
            token.ThrowIfCancellationRequested();
            resetEvidence();
            var result = await LegacyMixedLineMatcher.StreamTermEvidenceAsync(shared, original, PerLinePlans(activeRoots), inputs.Length,
                activeRoots, requireAll, metadata, allowed, lineBreaks,
                (body, position, roots, cancellation) => OrdinaryPerLineEvidenceAsync(body, position, roots, metadata, allowed, lineBreaks, cancellation),
                (body, position, term, roots, cancellation) => OrdinaryPerLineTermEvidenceAsync(body, position, term, roots, metadata, allowed, lineBreaks, cancellation),
                (_, _, _, _, _) => { }, (offset, length, term, roots, block, start) => observe(offset, length, term.Slot, roots, block, start),
                token, maximumEvidence: maxEvidence, explain: explain).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var sourceConfirmed = result is not null && complete();
            token.ThrowIfCancellationRequested();
            return sourceConfirmed ? result! : throw new LegacyEvidenceUnavailableException();
        }
        catch (Exception error)
        {
            tee.Dispose();
            if (tee.CleanupFailed) LegacySnapshotCleanup.MarkFailure(error);
            throw;
        }
    }

    private async Task<MatchEvaluation> StreamPerLineEvidenceAsync(TextReader reader,
        Action<long, int, ulong, string, int> observe, Func<bool> complete, Func<long, int, bool>? allowed,
        MetadataText? metadata, ulong activeRoots, TextLineBreaks lineBreaks, CancellationToken token,
        Action? reset, Action<ReadOnlyMemory<char>>? replaySource)
    {
        using var shared = await LegacySharedReplay.CaptureForReportAsync(reader, complete, token, openSnapshot).ConfigureAwait(false);
        if (shared is null) throw new LegacyEvidenceUnavailableException();
        var observerFailed = false;
        void Observe(long offset, int length, ulong roots, string block, int start)
        { try { observe(offset, length, roots, block, start); } catch { observerFailed = true; throw; } }
        Task<MatchEvaluation?> Run(LegacySharedReplay source) => LegacyMixedLineMatcher.StreamEvidenceAsync(source, original,
            PerLinePlans(activeRoots), inputs.Length, activeRoots, requireAll, metadata, allowed, lineBreaks,
            (body, position, roots, cancellation) => OrdinaryPerLineEvidenceAsync(body, position, roots, metadata, allowed, lineBreaks, cancellation), Observe, token);
        MatchEvaluation? result;
        try { result = await Run(shared).ConfigureAwait(false); }
        catch (IOException error) when (reset is not null && !observerFailed && shared.SnapshotBacked &&
            error is not LegacyTextReplayUnconfirmedException && !LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
        {
            using var recovered = await RecoverPerLineReportSourceAsync(shared, reader, reset, replaySource, token, error).ConfigureAwait(false);
            if (recovered is null) throw;
            result = await Run(recovered).ConfigureAwait(false);
        }
        if (result is null) throw new LegacyEvidenceUnavailableException();
        var confirmed = complete();
        token.ThrowIfCancellationRequested();
        return confirmed ? result : throw new LegacyTextReplayUnconfirmedException();
    }

    private async Task<MatchEvaluation> StreamPerLineTermEvidenceAsync(TextReader reader,
        Action<long, int, ulong, string, int> observePosition,
        Action<long, int, ConfiguredMatchTerm, ulong, string, int> observeTerm, Func<bool> complete,
        Func<long, int, bool>? allowed, MetadataText? metadata, ulong activeRoots, TextLineBreaks lineBreaks, CancellationToken token,
        Action? reset, Action<ReadOnlyMemory<char>>? replaySource, Func<long?>? confirmedClosedLineRevision = null,
        Action? confirmedPartialRows = null)
    {
        var revision = !complete() ? confirmedClosedLineRevision?.Invoke() : null;
        var partial = revision is > 0;
        bool ConfirmPartial() => partial && confirmedClosedLineRevision!() == revision;
        using var shared = await LegacySharedReplay.CaptureForReportAsync(reader, () => complete() || ConfirmPartial(), token, openSnapshot).ConfigureAwait(false);
        if (shared is null) throw new LegacyEvidenceUnavailableException();
        var observerFailed = false;
        void Position(long offset, int length, ulong roots, string block, int start)
        { try { observePosition(offset, length, roots, block, start); } catch { observerFailed = true; throw; } }
        void Term(long offset, int length, ConfiguredMatchTerm term, ulong roots, string block, int start)
        { try { observeTerm(offset, length, term, roots, block, start); } catch { observerFailed = true; throw; } }
        Task<MatchEvaluation?> Run(LegacySharedReplay source) => LegacyMixedLineMatcher.StreamTermEvidenceAsync(source, original, PerLinePlans(activeRoots), inputs.Length,
            activeRoots, requireAll, metadata, allowed, lineBreaks,
            (body, position, roots, cancellation) => OrdinaryPerLineEvidenceAsync(body, position, roots, metadata, allowed, lineBreaks, cancellation),
            (body, position, term, roots, cancellation) => OrdinaryPerLineTermEvidenceAsync(body, position, term, roots, metadata, allowed, lineBreaks, cancellation),
            Position, Term, token, explain: !partial, confirmedClosedLineRevision: partial ? confirmedClosedLineRevision : null);
        MatchEvaluation? result;
        try { result = await Run(shared).ConfigureAwait(false); }
        catch (IOException error) when (reset is not null && !observerFailed && shared.SnapshotBacked &&
            error is not LegacyTextReplayUnconfirmedException && !LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
        {
            using var recovered = await RecoverPerLineReportSourceAsync(shared, reader, reset, replaySource, token, error).ConfigureAwait(false);
            if (recovered is null) throw;
            result = await Run(recovered).ConfigureAwait(false);
        }
        if (result is null) throw new LegacyEvidenceUnavailableException();
        var confirmed = partial ? ConfirmPartial() : complete();
        token.ThrowIfCancellationRequested();
        if (!confirmed) throw new LegacyTextReplayUnconfirmedException();
        if (partial) confirmedPartialRows?.Invoke();
        return result;
    }

    private static async Task<LegacySharedReplay?> RecoverPerLineReportSourceAsync(LegacySharedReplay shared, TextReader reader,
        Action reset, Action<ReadOnlyMemory<char>>? observeSource, CancellationToken token, Exception originalFailure)
    {
        if (reader is not ILegacyTextReplaySource { CanReplayLegacyText: true } source) return null;
        var length = shared.CharacterCount;
        var layout = (reader as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;
        try { await DisposeBeforeReportRecoveryAsync(() => { shared.Dispose(); return ValueTask.CompletedTask; }).ConfigureAwait(false); }
        catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
        { cleanup.Data["LegacySnapshotReadFailure"] = originalFailure; throw; }
        token.ThrowIfCancellationRequested(); reset(); token.ThrowIfCancellationRequested();
        var recovered = LegacySharedReplay.FromReplay(source, layout, length);
        try
        {
            if (observeSource is not null)
            {
                await using var lease = await recovered.OpenVerifiedReaderAsync(token).ConfigureAwait(false);
                var buffer = new char[8192]; long seen = 0;
                try
                {
                    int read;
                    while ((read = await lease.Reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
                    { seen = checked(seen + read); observeSource(buffer.AsMemory(0, read)); }
                    if (seen != length) throw new LegacyTextReplayUnconfirmedException();
                    await lease.ConfirmAsync(token).ConfigureAwait(false);
                }
                finally { Array.Clear(buffer); }
            }
            return recovered;
        }
        catch { recovered.Dispose(); throw; }
    }

    private async Task<MatchEvaluation> EvaluatePerLineAsync(TextReader reader, bool complete, int maxEvidence,
        CancellationToken token, Func<bool>? sourceComplete, Func<long, int, bool>? allowed, bool explain,
        MetadataText? metadata, ulong activeRoots, TextLineBreaks lineBreaks)
        => (await EvaluatePerLineDetailedAsync(reader, complete, maxEvidence, token, sourceComplete, allowed,
            explain, metadata, activeRoots, lineBreaks).ConfigureAwait(false)).Evaluation;

    private async Task<TextScanResult> EvaluatePerLineDetailedAsync(TextReader reader, bool complete, int maxEvidence,
        CancellationToken token, Func<bool>? sourceComplete, Func<long, int, bool>? allowed, bool explain,
        MetadataText? metadata, ulong activeRoots, TextLineBreaks lineBreaks)
    {
        var prepared = await PreparePerLineAsync(reader, complete, sourceComplete, allowed, explain, metadata, activeRoots,
            lineBreaks, maxEvidence, null, token).ConfigureAwait(false);
        using var shared = prepared.Shared;
        MatchEvaluation Fallback() => Unavailable(prepared.Backup.Evaluation, legacyRoots & activeRoots, prepared.Backup.EvidenceEligibleCount);
        if (shared is null) return new(Fallback(), prepared.Characters, prepared.Characters, false);
        Task<MatchEvaluation?> Run(LegacySharedReplay source) => LegacyMixedLineMatcher.EvaluateAsync(source, original,
            PerLinePlans(activeRoots), inputs.Length, activeRoots, requireAll, maxEvidence, explain, metadata, allowed, lineBreaks,
            (body, observe, roots, cancellation) => OrdinaryPerLineEvidenceAsync(body, observe, roots, metadata, allowed, lineBreaks, cancellation),
            token);
        MatchEvaluation evaluation;
        try
        {
            evaluation = await Run(shared).ConfigureAwait(false) ?? Fallback();
        }
        catch (Exception error) when (IsScratchFailure(error) && error is not LegacyTextReplayUnconfirmedException &&
            !LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
        {
            token.ThrowIfCancellationRequested();
            if (shared.SnapshotBacked)
            {
                using var recovered = await RecoverPerLineReportSourceAsync(shared, reader, static () => { }, null, token, error).ConfigureAwait(false);
                if (recovered is not null)
                {
                    try { evaluation = await Run(recovered).ConfigureAwait(false) ?? Fallback(); }
                    catch (Exception retry) when (IsScratchFailure(retry) && retry is not LegacyTextReplayUnconfirmedException &&
                        !LegacySnapshotCleanup.HasUnconfirmedCleanup(retry)) { token.ThrowIfCancellationRequested(); evaluation = Fallback(); }
                }
                else evaluation = Fallback();
            }
            else evaluation = Fallback();
        }
        var confirmed = sourceComplete?.Invoke() ?? complete;
        token.ThrowIfCancellationRequested();
        if (!confirmed) throw new LegacyTextReplayUnconfirmedException();
        return new(evaluation, prepared.Characters, prepared.Characters, false);
    }

    private async Task<NavigationEvaluation> NavigatePerLineAsync(TextReader reader, NavigationWindow window,
        Func<bool> complete, Func<long, int, bool>? allowed, MetadataText? metadata, ulong activeRoots,
        TextLineBreaks lineBreaks, CancellationToken token)
    {
        var prepared = await PreparePerLineAsync(reader, false, complete, allowed, true, metadata, activeRoots,
            lineBreaks, 0, window, token).ConfigureAwait(false);
        using var shared = prepared.Shared;
        async Task<NavigationEvaluation> Fallback()
        {
            if (!prepared.RequestedPage) throw new LegacyEvidenceUnavailableException();
            return await NavigateFallbackAsync(reader, window, complete, allowed, metadata, activeRoots,
                legacyRoots & activeRoots, lineBreaks, token, prepared.Backup).ConfigureAwait(false);
        }
        if (shared is null) return await Fallback().ConfigureAwait(false);
        Task<NavigationEvaluation?> Run(LegacySharedReplay source) => LegacyMixedLineMatcher.NavigateAsync(source, original,
            PerLinePlans(activeRoots), inputs.Length, activeRoots, requireAll, window, metadata, allowed, lineBreaks,
            (body, observe, roots, cancellation) => OrdinaryPerLineEvidenceAsync(body, observe, roots, metadata, allowed, lineBreaks, cancellation),
            token);
        NavigationEvaluation navigation;
        try
        {
            navigation = await Run(shared).ConfigureAwait(false) ?? await Fallback().ConfigureAwait(false);
        }
        catch (Exception error) when (IsScratchFailure(error) && error is not LegacyTextReplayUnconfirmedException &&
            !LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
        {
            token.ThrowIfCancellationRequested();
            if (shared.SnapshotBacked)
            {
                using var recovered = await RecoverPerLineReportSourceAsync(shared, reader, static () => { }, null, token, error).ConfigureAwait(false);
                if (recovered is not null)
                {
                    try { navigation = await Run(recovered).ConfigureAwait(false) ?? await Fallback().ConfigureAwait(false); }
                    catch (Exception retry) when (IsScratchFailure(retry) && retry is not LegacyTextReplayUnconfirmedException &&
                        !LegacySnapshotCleanup.HasUnconfirmedCleanup(retry)) { token.ThrowIfCancellationRequested(); navigation = await Fallback().ConfigureAwait(false); }
                }
                else navigation = await Fallback().ConfigureAwait(false);
            }
            else navigation = await Fallback().ConfigureAwait(false);
        }
        var confirmed = complete();
        token.ThrowIfCancellationRequested();
        return confirmed ? navigation : throw new LegacyTextReplayUnconfirmedException();
    }
}
