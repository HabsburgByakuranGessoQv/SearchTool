namespace Search.Engine;

/// <summary>Decisions use only stable observations. The span is valid only during this call.</summary>
public delegate bool CanStopText(ReadOnlySpan<MatchDecision> bodyRoots);

/// <summary>CharactersRead includes pre-read UTF-16 code units; StableOffset is the consumed frontier, not a seek cursor.</summary>
public sealed record TextScanResult(MatchEvaluation Evaluation, long CharactersRead, long StableOffset, bool StoppedEarly);

public sealed partial class CompiledCondition
{
    /// <summary>
    /// Reads until the caller accepts the stable root decisions, or the reader reaches EOF.
    /// An early result retains unknown rules and incomplete counts; the pending tail is never finalized as EOF.
    /// The caller owns the reader, including any source identity checks and later replay.
    /// </summary>
    public async Task<TextScanResult> EvaluateUntilAsync(
        TextReader reader,
        CanStopText canStop,
        bool complete = true,
        int maxEvidence = 200,
        CancellationToken cancellationToken = default,
        Func<bool>? completionProvider = null,
        Func<long, int, bool>? occurrenceAllowed = null,
        bool explain = false,
        MetadataText? metadata = null,
        ulong activeRoots = ulong.MaxValue, TextLineBreaks lineBreaks = default)
    {
        ArgumentNullException.ThrowIfNull(canStop);
        var progress = new EarlyStop(canStop, roots.Length);
        var evaluation = await EvaluateCoreAsync(reader, complete, maxEvidence, cancellationToken,
            completionProvider, occurrenceAllowed, explain, metadata, activeRoots, progress, lineBreaks: lineBreaks).ConfigureAwait(false);
        return new(evaluation, progress.CharactersRead, progress.StableOffset, progress.StoppedEarly);
    }

    private sealed class EarlyStop(CanStopText canStop, int rootCount)
    {
        private readonly MatchDecision[] decisions = new MatchDecision[rootCount];
        internal long CharactersRead { get; private set; }
        internal long StableOffset { get; private set; }
        internal bool StoppedEarly { get; private set; }

        internal void Observe(long charactersRead, long stableOffset)
        {
            CharactersRead = charactersRead;
            StableOffset = stableOffset;
        }

        internal bool TryStop(Scan scan, long charactersRead, long stableOffset, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Observe(charactersRead, stableOffset);
            scan.CopyStableDecisions(decisions);
            var stop = canStop(decisions);
            token.ThrowIfCancellationRequested();
            StoppedEarly = stop;
            return stop;
        }
    }
}
