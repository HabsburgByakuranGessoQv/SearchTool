using Search.Engine;

namespace Search.Application;

internal sealed partial class LegacyBodyMatcher
{
    internal async Task<MatchEvaluation> StreamTermEvidenceAsync(TextReader reader,
        Action<long, int, ulong, string, int> observePosition,
        Action<long, int, ConfiguredMatchTerm, ulong, string, int> observeTerm,
        Func<bool> complete, Func<long, int, bool>? allowed, MetadataText? metadata, ulong activeRoots,
        TextLineBreaks lineBreaks, CancellationToken token, Action? reset = null,
        Action<ReadOnlyMemory<char>>? replaySource = null,
        Func<bool>? capturedSnapshotComplete = null, Action? confirmedPartialRows = null,
        Func<long?>? confirmedClosedLineRevision = null)
    {
        using var slot = await EnterAsync(token).ConfigureAwait(false);
        if (replaySource is not null && reset is null) throw new ArgumentException("报告正文重读需要重置暂存。");
        if ((perLineRoots & activeRoots) != 0)
            return await StreamPerLineTermEvidenceAsync(reader, observePosition, observeTerm, complete, allowed,
                metadata, activeRoots, lineBreaks, token, reset, replaySource, confirmedClosedLineRevision,
                confirmedPartialRows).ConfigureAwait(false);
        return await StreamTermEvidenceCoreAsync(reader, observePosition, observeTerm, complete, allowed,
            metadata, activeRoots, lineBreaks, token, reset, replaySource, capturedSnapshotComplete, confirmedPartialRows).ConfigureAwait(false);
    }

    private async Task<MatchEvaluation> StreamTermEvidenceCoreAsync(TextReader reader,
        Action<long, int, ulong, string, int> observePosition,
        Action<long, int, ConfiguredMatchTerm, ulong, string, int> observeTerm,
        Func<bool> complete, Func<long, int, bool>? allowed, MetadataText? metadata, ulong activeRoots,
        TextLineBreaks lineBreaks, CancellationToken token, Action? reset = null,
        Action<ReadOnlyMemory<char>>? replaySource = null,
        Func<bool>? capturedSnapshotComplete = null, Action? confirmedPartialRows = null)
    {
        if (replaySource is not null && reset is null) throw new ArgumentException("报告正文重读需要重置暂存。");
        await using var prepared = await PrepareAsync(reader, false, complete, allowed, true, metadata, activeRoots, lineBreaks, token,
                capturedSnapshotComplete: capturedSnapshotComplete)
            .ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            // Term slots come from this prepared matcher, not the original
            // unpruned tree: unmatched legacy rows cannot acquire counts.
            if (!prepared.Available) throw new LegacyEvidenceUnavailableException();
            var observerFailed = false;
            void Position(long offset, int length, ulong roots, string block, int start)
            {
                try { observePosition(offset, length, roots, block, start); }
                catch { observerFailed = true; throw; }
            }
            void Term(long offset, int length, ConfiguredMatchTerm term, ulong roots, string block, int start)
            {
                try { observeTerm(offset, length, term, roots, block, start); }
                catch { observerFailed = true; throw; }
            }
            MatchEvaluation result;
            Func<bool> effectiveComplete = prepared.PartialRowsConfirmed ? () => false : complete;
            try { result = await prepared.Matcher.EvaluateTermEvidenceAsync(prepared.Reader, Position, Term,
                token, effectiveComplete, allowed, metadata, activeRoots, lineBreaks).ConfigureAwait(false); }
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
                result = await recovered.Matcher.EvaluateTermEvidenceAsync((TextReader?)replayReader ?? recovered.Reader, Position, Term,
                    token, complete, allowed, metadata, activeRoots, lineBreaks).ConfigureAwait(false);
                recovered.RequireConfirmedReplay(token);
                return Finish(result, recovered);
            }
            token.ThrowIfCancellationRequested();
            prepared.RequireConfirmedReplay(token);
            if (prepared.PartialRowsConfirmed && capturedSnapshotComplete?.Invoke() != true)
                throw new IOException("提取内容或文件身份无法确认，请重新检查。");
            var finished = Finish(result, prepared);
            if (prepared.PartialRowsConfirmed) confirmedPartialRows?.Invoke();
            return finished;
        }
        catch (Exception error) { await prepared.DisposeAfterFailureAsync(error).ConfigureAwait(false); throw; }
    }
}

