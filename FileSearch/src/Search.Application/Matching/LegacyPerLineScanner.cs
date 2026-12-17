using Search.Contracts;
using Search.Engine;

namespace Search.Application;

internal sealed record LegacyPerLineScanResult(MatchDecision Decision, long Count, MatchOccurrence[] Occurrences)
{
    internal bool CountComplete { get; init; } = true;
}
internal sealed record LegacyPerLineNavigationResult(MatchDecision Decision, long Count, MatchOccurrence[] Page,
    bool HasPrevious, bool HasNext, NavigationContext[] Contexts);
// Count is only evidence from verified closed lines, never the whole-file total.
internal sealed record LegacyPartialLineScanResult(MatchDecision Decision, long Count, MatchOccurrence[] Occurrences)
{
    internal bool CountComplete => false;
}

internal static class LegacyPerLineScanner
{
    // The caller must independently prove that each extracted line corresponds to
    // a complete original line under the selected line-break settings; an immutable
    // captured stream or an ignored segment separator alone is not proof. The proof
    // owner must advance its positive revision whenever source or scope changes and
    // never reuse an earlier revision during this operation.
    internal static async Task<LegacyPartialLineScanResult?> ScanConfirmedClosedLinesAsync(TextReader reader,
        LegacyRowBatchMatcher matcher, bool requireAll, ContentLineRange? range, TextLineBreaks lineBreaks,
        Func<TextLineBreaks, long?> extractedLineRevision, Func<long, int, bool>? occurrenceAllowed, int maximumLineCharacters,
        int maximumLinePositions, int maximumEvidence, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(reader); ArgumentNullException.ThrowIfNull(matcher);
        ArgumentNullException.ThrowIfNull(extractedLineRevision);
        token.ThrowIfCancellationRequested();
        if ((reader as IImmutableContentReader)?.ImmutableContent is null) return null;
        var revision = extractedLineRevision(lineBreaks);
        token.ThrowIfCancellationRequested();
        if (revision is null or <= 0) return null;
        bool ConfirmLines() => extractedLineRevision(lineBreaks) == revision;
        using var shared = await LegacySharedReplay.CaptureAsync(reader, ConfirmLines, token).ConfigureAwait(false);
        if (shared is null) return null;
        using var replay = shared.OpenReader();
        var result = await ScanCoreAsync(replay, matcher, requireAll, range, lineBreaks, ConfirmLines,
            occurrenceAllowed, maximumLineCharacters, maximumLinePositions, maximumEvidence, null, token,
            closedLinesOnly: true).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result is null || !ConfirmLines()) return null;
        return new(result.Decision == MatchDecision.Matched ? MatchDecision.Matched : MatchDecision.Undetermined,
            result.Count, result.Occurrences);
    }

    // Nothing escapes before the caller confirms that the full source stayed valid.
    internal static async Task<LegacyPerLineScanResult?> ScanAsync(TextReader reader, LegacyRowBatchMatcher matcher,
        bool requireAll, ContentLineRange? range, TextLineBreaks lineBreaks, Func<bool> sourceComplete,
        Func<long, int, bool>? occurrenceAllowed, int maximumLineCharacters, int maximumLinePositions,
        int maximumEvidence, CancellationToken token, Func<LegacyEncryptedSnapshot>? openOverflowSnapshot = null)
        => await ScanCoreAsync(reader, matcher, requireAll, range, lineBreaks, sourceComplete, occurrenceAllowed,
            maximumLineCharacters, maximumLinePositions, maximumEvidence, null, token, openOverflowSnapshot).ConfigureAwait(false);

    // Observed positions are provisional until the complete source has been confirmed.
    internal static Task<LegacyPerLineScanResult?> StreamEvidenceAsync(TextReader reader, LegacyRowBatchMatcher matcher,
        bool requireAll, ContentLineRange? range, TextLineBreaks lineBreaks, Func<bool> sourceComplete,
        Func<long, int, bool>? occurrenceAllowed, int maximumLineCharacters, int maximumLinePositions,
        Action<MatchOccurrence> observe, CancellationToken token, Func<LegacyEncryptedSnapshot>? openOverflowSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(observe);
        return ScanCoreAsync(reader, matcher, requireAll, range, lineBreaks, sourceComplete, occurrenceAllowed,
            maximumLineCharacters, maximumLinePositions, 0, null, token, openOverflowSnapshot, observe);
    }

    internal static async Task<LegacyPerLineScanResult?> AddToUnionAsync(TextReader reader, LegacyRowBatchMatcher matcher,
        bool requireAll, ContentLineRange? range, TextLineBreaks lineBreaks, Func<bool> sourceComplete,
        Func<long, int, bool>? occurrenceAllowed, int maximumLineCharacters, int maximumLinePositions,
        LegacyPositionUnion union, int sourceIndex, int rootIndex, CancellationToken token,
        Func<LegacyEncryptedSnapshot>? openOverflowSnapshot = null, bool confirmedClosedLinesOnly = false,
        Func<long?>? closedLineRevision = null)
    {
        ArgumentNullException.ThrowIfNull(union);
        try
        {
            ArgumentNullException.ThrowIfNull(sourceComplete);
            // This mode is not a claim about the full source. Its caller must
            // independently prove original-line identity and advance the positive
            // revision whenever the source, scope, or line interpretation changes.
            if (confirmedClosedLinesOnly && closedLineRevision is null) throw new ArgumentNullException(nameof(closedLineRevision));
            var revision = confirmedClosedLinesOnly ? closedLineRevision!() : null;
            if (confirmedClosedLinesOnly && revision is null or <= 0) { union.Invalidate(); return null; }
            bool Confirm() => sourceComplete() && (!confirmedClosedLinesOnly || closedLineRevision!() == revision);
            if (rootIndex is < 0 or >= 64) throw new ArgumentOutOfRangeException(nameof(rootIndex));
            if (reader is ILegacySharedReplayReader shared)
            {
                if (!shared.IsAtStart) throw new InvalidDataException("匹配来源位置无法确认。");
                union.BindSource(sourceIndex, shared.SharedSource);
            }
            var result = await ScanCoreAsync(reader, matcher, requireAll, range, lineBreaks, Confirm,
                occurrenceAllowed, maximumLineCharacters, maximumLinePositions, 0, null, token, openOverflowSnapshot,
                observePosition: (offset, length) => union.Add(sourceIndex, offset, length, 1UL << rootIndex, token),
                closedLinesOnly: confirmedClosedLinesOnly).ConfigureAwait(false);
            if (result is not null && reader is ILegacySharedReplayReader { ReachedEnd: false })
                throw new InvalidDataException("匹配正文未完整读取。");
            token.ThrowIfCancellationRequested();
            union.Confirm(sourceIndex, result is not null, result?.Count);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch { union.Invalidate(); throw; }
    }

    // Every callback is provisional until the full source is confirmed.
    internal static async Task<MatchDecision?> StreamTermsAsync(TextReader reader, LegacyRowBatchMatcher matcher,
        bool requireAll, ContentLineRange? range, TextLineBreaks lineBreaks, Func<bool> sourceComplete,
        Func<long, int, bool>? occurrenceAllowed, int maximumLineCharacters,
        Action<long, int, long, int, ConfiguredMatchTerm, ulong, string, int> observe, CancellationToken token,
        Func<LegacyEncryptedSnapshot>? openOverflowSnapshot = null, bool confirmedClosedLinesOnly = false,
        Func<long?>? closedLineRevision = null)
    {
        ArgumentNullException.ThrowIfNull(reader); ArgumentNullException.ThrowIfNull(matcher);
        ArgumentNullException.ThrowIfNull(sourceComplete); ArgumentNullException.ThrowIfNull(observe);
        if (confirmedClosedLinesOnly && closedLineRevision is null) throw new ArgumentNullException(nameof(closedLineRevision));
        var revision = confirmedClosedLinesOnly ? closedLineRevision!() : null;
        if (confirmedClosedLinesOnly && revision is null or <= 0) return null;
        if (range?.IsValid() == false) throw new ArgumentException("正文行范围无效。", nameof(range));
        var layout = (reader as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;
        var shared = (reader as ILegacySharedReplayReader)?.SharedSource;
        Func<LegacyEncryptedSnapshot>? overflow = openOverflowSnapshot ??
            ((reader as IEncryptedSnapshotEligible)?.AllowEncryptedSnapshot == true ? () => new LegacyEncryptedSnapshot() : null);
        var matched = false;
        await foreach (var line in LegacyPerLineReader.ReadAsync(reader, lineBreaks, maximumLineCharacters, token: token,
            range: range, openOverflowSnapshot: overflow).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (confirmedClosedLinesOnly && !line.HasTerminator) continue;
            void Term(long offset, int length, int batch, ConfiguredMatchTerm term, ulong rows, string block, int start) =>
                observe(offset, length, line.Number, batch, term, rows, block, start);
            var decision = line.Snapshot is { } snapshot
                ? await matcher.StreamIsolatedReplayTermsAsync(snapshot, line.SnapshotLength, line.Offset, line.Number, requireAll,
                    lineBreaks, occurrenceAllowed, Term, token, layout, line.ByteOffset, line.HasCrLfTerminator).ConfigureAwait(false)
                : line.ReopenRange
                ? await matcher.StreamIsolatedSourceRangeTermsAsync(shared ?? throw new InvalidDataException("正文重读来源无法确认。"),
                    line.SnapshotLength, line.Offset, line.Number, requireAll, lineBreaks, occurrenceAllowed, Term, token,
                    layout, line.ByteOffset, line.HasCrLfTerminator).ConfigureAwait(false)
                : await matcher.StreamIsolatedLineTermsAsync(line.ImmutableLine ?? line.Text.AsMemory(), line.Offset, line.Number, requireAll,
                    lineBreaks, occurrenceAllowed, Term, token, layout, line.ByteOffset, line.HasCrLfTerminator).ConfigureAwait(false);
            if (decision is null or MatchDecision.Undetermined) return null;
            if (decision == MatchDecision.Matched) matched = true;
        }
        token.ThrowIfCancellationRequested();
        if (!sourceComplete() || confirmedClosedLinesOnly && closedLineRevision!() != revision) return null;
        token.ThrowIfCancellationRequested();
        return matched ? MatchDecision.Matched : confirmedClosedLinesOnly ? MatchDecision.Undetermined : MatchDecision.NotMatched;
    }

    internal static async Task<MatchDecision?> AddTermsToSpoolAsync(TextReader reader, LegacyRowBatchMatcher matcher,
        bool requireAll, ContentLineRange? range, TextLineBreaks lineBreaks, Func<bool> sourceComplete,
        Func<long, int, bool>? occurrenceAllowed, int maximumLineCharacters, LegacyTermSpool spool,
        LegacyReportTermSlots slots, int sourceIndex, int rootIndex, CancellationToken token,
        Func<LegacyEncryptedSnapshot>? openOverflowSnapshot = null, bool confirmedClosedLinesOnly = false,
        Func<long?>? closedLineRevision = null)
    {
        ArgumentNullException.ThrowIfNull(spool);
        try
        {
            ArgumentNullException.ThrowIfNull(slots);
            if (rootIndex is < 0 or >= 64) throw new ArgumentOutOfRangeException(nameof(rootIndex));
            if (reader is not ILegacySharedReplayReader shared || !shared.IsAtStart)
                throw new InvalidDataException("关键词来源位置无法确认。");
            spool.BindSource(sourceIndex, shared.SharedSource);
            var result = await StreamTermsAsync(reader, matcher, requireAll, range, lineBreaks, sourceComplete,
                occurrenceAllowed, maximumLineCharacters, (offset, length, _, batch, term, rows, block, start) =>
                {
                    if (rows == 0 || start < 0 || start > block.Length - length)
                        throw new InvalidDataException("关键词位置无法确认。");
                    var mapped = slots.Map(sourceIndex, batch, term, perLine: true);
                    spool.Add(sourceIndex, offset, length, mapped.Slot, 1UL << rootIndex, token);
                }, token, openOverflowSnapshot, confirmedClosedLinesOnly, closedLineRevision).ConfigureAwait(false);
            if (result is not null && !shared.ReachedEnd) throw new InvalidDataException("关键词正文未完整读取。");
            token.ThrowIfCancellationRequested();
            spool.Confirm(sourceIndex, result is not null);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch { spool.Invalidate(); throw; }
    }

    // This page is provisional until the same full-source check used by scanning succeeds.
    internal static async Task<LegacyPerLineNavigationResult?> NavigateAsync(TextReader reader, LegacyRowBatchMatcher matcher,
        bool requireAll, ContentLineRange? range, TextLineBreaks lineBreaks, Func<bool> sourceComplete,
        Func<long, int, bool>? occurrenceAllowed, int maximumLineCharacters, int maximumLinePositions,
        NavigationWindow window, CancellationToken token, Func<LegacyEncryptedSnapshot>? openOverflowSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.PageSize is < 1 or > 32 || window.MaxWordCharacters is < 4096 or > 32768 ||
            window.IncludedRoots != ulong.MaxValue || window.Cursor is { } cursor &&
            (cursor.Offset < 0 || cursor.Length <= 0 || cursor.Offset > long.MaxValue - cursor.Length))
            throw new ArgumentException("位置范围无效，请重新选择。", nameof(window));
        var collector = new PageCollector(window);
        var result = await ScanCoreAsync(reader, matcher, requireAll, range, lineBreaks, sourceComplete,
            occurrenceAllowed, maximumLineCharacters, maximumLinePositions, 0, collector, token, openOverflowSnapshot).ConfigureAwait(false);
        return result is null ? null : collector.Finish(result.Decision, result.Count);
    }

    private static async Task<LegacyPerLineScanResult?> ScanCoreAsync(TextReader reader, LegacyRowBatchMatcher matcher,
        bool requireAll, ContentLineRange? range, TextLineBreaks lineBreaks, Func<bool> sourceComplete,
        Func<long, int, bool>? occurrenceAllowed, int maximumLineCharacters, int maximumLinePositions,
        int maximumEvidence, PageCollector? collector, CancellationToken token, Func<LegacyEncryptedSnapshot>? openOverflowSnapshot = null,
        Action<MatchOccurrence>? observe = null, Action<long, int>? observePosition = null, bool closedLinesOnly = false)
    {
        ArgumentNullException.ThrowIfNull(reader); ArgumentNullException.ThrowIfNull(matcher);
        ArgumentNullException.ThrowIfNull(sourceComplete);
        if (range?.IsValid() == false) throw new ArgumentException("正文行范围无效。", nameof(range));
        if (maximumEvidence is < 0 or > 10000) throw new ArgumentOutOfRangeException(nameof(maximumEvidence));
        if (observePosition is not null && (observe is not null || collector is not null || maximumEvidence != 0))
            throw new ArgumentException("位置流不能同时输出正文或导航上下文。");
        token.ThrowIfCancellationRequested();
        var evidence = new List<MatchOccurrence>(Math.Min(maximumEvidence, 200));
        var byteLayout = (reader as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;
        var shared = (reader as ILegacySharedReplayReader)?.SharedSource;
        Func<LegacyEncryptedSnapshot>? overflow = openOverflowSnapshot ??
            ((reader as IEncryptedSnapshotEligible)?.AllowEncryptedSnapshot == true ? () => new LegacyEncryptedSnapshot() : null);
        long count = 0;
        var matched = false;
        await foreach (var line in LegacyPerLineReader.ReadAsync(reader, lineBreaks, maximumLineCharacters, token: token,
            range: range, openOverflowSnapshot: overflow).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (closedLinesOnly && !line.HasTerminator) continue;
            MatchEvaluation[]? decisions = null;
            var result = line.Snapshot is { } snapshot
                ? await matcher.EvaluateIsolatedReplayAsync(snapshot, line.SnapshotLength, line.Offset, line.Number, requireAll,
                    maximumLinePositions, lineBreaks, occurrenceAllowed, token, value => decisions = value,
                    byteLayout, line.ByteOffset, line.HasCrLfTerminator).ConfigureAwait(false)
                : line.ReopenRange
                ? await matcher.EvaluateIsolatedSourceRangeAsync(shared ?? throw new InvalidDataException("正文重读来源无法确认。"),
                    line.SnapshotLength, line.Offset, line.Number, requireAll, maximumLinePositions, lineBreaks, occurrenceAllowed,
                    token, value => decisions = value, byteLayout, line.ByteOffset, line.HasCrLfTerminator).ConfigureAwait(false)
                : await matcher.EvaluateIsolatedLineAsync(line.ImmutableLine ?? line.Text.AsMemory(), line.Offset, line.Number, requireAll,
                    maximumLinePositions, lineBreaks, occurrenceAllowed, token, value => decisions = value,
                    byteLayout, line.ByteOffset, line.HasCrLfTerminator).ConfigureAwait(false);
            MatchDecision? decision;
            if (result is null)
            {
                if (decisions is null) return null;
                bool Capture(long offset, int length) => observe is not null || evidence.Count < maximumEvidence || collector?.Wants(offset, length) == true;
                void CountOnly() { token.ThrowIfCancellationRequested(); count = checked(count + 1); }
                decision = line.Snapshot is { } denseSnapshot
                    ? await matcher.StreamDenseIsolatedReplayAsync(denseSnapshot, line.SnapshotLength, line.Offset, line.Number, requireAll,
                        lineBreaks, occurrenceAllowed, Add, Capture, CountOnly, decisions, token,
                        byteLayout, line.ByteOffset, line.HasCrLfTerminator, observePosition is null ? null : AddPosition).ConfigureAwait(false)
                    : line.ReopenRange
                    ? await matcher.StreamDenseIsolatedSourceRangeAsync(shared ?? throw new InvalidDataException("正文重读来源无法确认。"),
                        line.SnapshotLength, line.Offset, line.Number, requireAll, lineBreaks, occurrenceAllowed, Add, Capture,
                        CountOnly, decisions, token, byteLayout, line.ByteOffset, line.HasCrLfTerminator,
                        observePosition is null ? null : AddPosition).ConfigureAwait(false)
                    : await matcher.StreamDenseIsolatedLineAsync(line.ImmutableLine ?? line.Text.AsMemory(), line.Offset, line.Number, requireAll,
                        lineBreaks, occurrenceAllowed, Add, Capture, CountOnly, decisions, token,
                        byteLayout, line.ByteOffset, line.HasCrLfTerminator, observePosition is null ? null : AddPosition).ConfigureAwait(false);
            }
            else
            {
                decision = result.Value.Decision;
                foreach (var occurrence in result.Value.Occurrences) Add(occurrence);
            }
            if (decision is null or MatchDecision.Undetermined) return null;
            if (decision == MatchDecision.Matched) matched = true;
            if (collector is not null && (line.Snapshot is not null || line.ReopenRange))
                await collector.CompleteLineAsync(line, shared, token).ConfigureAwait(false);

            void Add(MatchOccurrence occurrence)
            {
                token.ThrowIfCancellationRequested();
                collector?.Add(occurrence, count, line);
                observe?.Invoke(occurrence);
                observePosition?.Invoke(occurrence.Offset, occurrence.Length);
                count = checked(count + 1);
                if (evidence.Count < maximumEvidence) evidence.Add(occurrence);
            }
            void AddPosition(long offset, int length)
            {
                token.ThrowIfCancellationRequested();
                observePosition!(offset, length);
                count = checked(count + 1);
            }
        }
        token.ThrowIfCancellationRequested();
        if (!sourceComplete()) return null;
        token.ThrowIfCancellationRequested();
        return new(matched ? MatchDecision.Matched : closedLinesOnly ? MatchDecision.Undetermined : MatchDecision.NotMatched, count, evidence.ToArray())
        { CountComplete = !closedLinesOnly };
    }

    private sealed class PageCollector(NavigationWindow window)
    {
        private readonly record struct Candidate(MatchOccurrence Hit, long Ordinal, NavigationContext? Context);
        private readonly Queue<Candidate> retained = new(window.PageSize);
        private NavigationCursor? previous;

        internal bool Wants(long offset, int length)
        {
            var position = new NavigationCursor(offset, length);
            if (window.Cursor is { } boundary && (window.Backward ? Compare(position, boundary) >= 0 : Compare(position, boundary) <= 0))
                return false;
            return window.Backward || retained.Count < window.PageSize;
        }

        internal void Add(MatchOccurrence hit, long ordinal, LegacyBodyLine line)
        {
            var position = new NavigationCursor(hit.Offset, hit.Length);
            if (position.Offset < 0 || position.Length <= 0 || position.Offset > long.MaxValue - position.Length ||
                previous is { } prior && Compare(position, prior) <= 0)
                throw new InvalidDataException("匹配位置顺序无法确认。");
            previous = position;
            if (window.Cursor is { } boundary && (window.Backward ? Compare(position, boundary) >= 0 : Compare(position, boundary) <= 0)) return;
            if (retained.Count == window.PageSize)
            {
                if (!window.Backward) return;
                retained.Dequeue();
            }
            var local = hit.Offset - line.Offset;
            var text = line.ImmutableLine ?? line.Text.AsMemory();
            var lineLength = line.Snapshot is null && !line.ReopenRange ? text.Length : line.SnapshotLength;
            if (local < 0 || local > lineLength || hit.Length > lineLength - local)
                throw new InvalidDataException("匹配位置不在原文行内。");
            if (line.Snapshot is not null || line.ReopenRange) { retained.Enqueue(new(hit, ordinal, null)); return; }
            var start = (int)Math.Max(0, local - 400);
            var end = (int)Math.Min(text.Length, local + hit.Length + 400);
            if (start > 0 && char.IsLowSurrogate(text.Span[start]) && char.IsHighSurrogate(text.Span[start - 1])) start--;
            if (end < text.Length && end > 0 && char.IsHighSurrogate(text.Span[end - 1]) && char.IsLowSurrogate(text.Span[end])) end++;
            if (start == 0 && char.IsLowSurrogate(text.Span[start]) && start < local) start++;
            if (end == text.Length && char.IsHighSurrogate(text.Span[end - 1]) && end > local + hit.Length) end--;
            retained.Enqueue(new(hit, ordinal, new(checked(line.Offset + start), text.Slice(start, end - start).ToString())));
        }

        internal async Task CompleteLineAsync(LegacyBodyLine line, LegacySharedReplay? source, CancellationToken token)
        {
            if (line.Snapshot is null && (!line.ReopenRange || source is null))
                throw new ArgumentException("逐行来源无效。", nameof(line));
            var candidates = retained.ToArray();
            var pending = new List<(int Index, int ReadStart, int Start, int End, char[] Text)>();
            try
            {
                for (var index = 0; index < candidates.Length; index++)
                {
                    var candidate = candidates[index];
                    var local = candidate.Hit.Offset - line.Offset;
                    if (candidate.Context is not null || local < 0 || local > line.SnapshotLength ||
                        candidate.Hit.Length > line.SnapshotLength - local || candidate.Hit.Length > window.MaxWordCharacters) continue;
                    var start = (int)Math.Max(0, local - 400);
                    var end = (int)Math.Min(line.SnapshotLength, local + candidate.Hit.Length + 400);
                    var readStart = Math.Max(0, start - 1);
                    var readEnd = end < line.SnapshotLength ? end + 1 : end;
                    pending.Add((index, readStart, start, end, new char[readEnd - readStart]));
                }
                if (pending.Count == 0) return;
                var last = pending.Max(item => item.ReadStart + item.Text.Length);
                await using var verified = line.ReopenRange
                    ? await source!.OpenVerifiedRangeAsync(line.Offset, line.SnapshotLength, line.ByteOffset, line.HasCrLfTerminator, token).ConfigureAwait(false) : null;
                using var reader = verified?.Reader ?? line.Snapshot!.OpenReader();
                var buffer = new char[8192];
                var position = 0;
                try
                {
                while (position < last)
                {
                    token.ThrowIfCancellationRequested();
                    var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, last - position)), token).ConfigureAwait(false);
                    if (read == 0) throw new InvalidDataException("逐行快照上下文不完整。");
                    foreach (var item in pending)
                    {
                        var first = Math.Max(position, item.ReadStart);
                        var end = Math.Min(position + read, item.ReadStart + item.Text.Length);
                        if (first < end) buffer.AsSpan(first - position, end - first).CopyTo(item.Text.AsSpan(first - item.ReadStart));
                    }
                    position += read;
                }
                if (verified is not null)
                {
                    while (await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) != 0) { }
                    await verified.ConfirmAsync(token).ConfigureAwait(false);
                }
                }
                finally { Array.Clear(buffer); }
                foreach (var item in pending)
                {
                    var candidate = candidates[item.Index];
                    var local = candidate.Hit.Offset - line.Offset;
                    var start = item.Start; var end = item.End;
                    char At(int index) => item.Text[index - item.ReadStart];
                    if (start > 0 && char.IsLowSurrogate(At(start)) && char.IsHighSurrogate(At(start - 1))) start--;
                    if (end < line.SnapshotLength && end > 0 && char.IsHighSurrogate(At(end - 1)) && char.IsLowSurrogate(At(end))) end++;
                    if (start == 0 && char.IsLowSurrogate(At(start)) && start < local) start++;
                    if (end == line.SnapshotLength && char.IsHighSurrogate(At(end - 1)) && end > local + candidate.Hit.Length) end--;
                    candidates[item.Index] = candidate with { Context = new(checked(line.Offset + start),
                        new string(item.Text, start - item.ReadStart, end - start)) };
                }
                retained.Clear();
                foreach (var candidate in candidates) retained.Enqueue(candidate);
            }
            finally { foreach (var item in pending) Array.Clear(item.Text); }
        }

        internal LegacyPerLineNavigationResult Finish(MatchDecision decision, long count)
        {
            var candidates = retained.ToArray();
            var selected = new List<Candidate>(candidates.Length);
            var characters = 0;
            if (window.Backward)
            {
                for (var i = candidates.Length - 1; i >= 0; i--) if (!Take(candidates[i])) break;
                selected.Reverse();
            }
            else foreach (var candidate in candidates) if (!Take(candidate)) break;
            return new(decision, count, selected.Select(item => item.Hit).ToArray(),
                selected.Count > 0 && selected[0].Ordinal > 0,
                selected.Count > 0 && selected[^1].Ordinal + 1 < count,
                selected.Select(item => item.Context ?? throw new InvalidDataException("逐行快照上下文无法确认。")).ToArray());

            bool Take(Candidate item)
            {
                if (item.Hit.Length > window.MaxWordCharacters - characters)
                {
                    if (selected.Count == 0) throw new InvalidDataException("单个匹配位置过大，无法显示。");
                    return false;
                }
                characters += item.Hit.Length;
                selected.Add(item);
                return true;
            }
        }

        private static int Compare(NavigationCursor left, NavigationCursor right)
        {
            var offset = left.Offset.CompareTo(right.Offset);
            return offset != 0 ? offset : left.Length.CompareTo(right.Length);
        }
    }
}
