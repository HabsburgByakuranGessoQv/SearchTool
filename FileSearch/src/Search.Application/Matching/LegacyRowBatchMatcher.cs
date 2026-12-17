using Search.Contracts;
using Search.Engine;

namespace Search.Application;

/// <summary>
/// Optional bounded evaluator for standalone legacy word-list rows. Every batch reads
/// the same immutable text snapshot. This is not a replacement for the normal matcher:
/// the caller must independently decide whether the overall rule matches, including
/// its AND/OR relation and any filename or other conditions.
/// </summary>
internal sealed class LegacyRowBatchMatcher
{
    private const int BatchSize = 64;
    internal const int MaximumSnapshotCharacters = 1_048_576;
    private const int MaximumBatchEvidence = 10_000;
    private readonly CompiledCondition[] batches;
    private readonly int[] batchRows;
    private readonly RuleCondition[] isolatedRows;
    private readonly Func<Stream> openDenseScratch;
    private readonly long maximumDenseScratchBytes;
    // Zero is unknown; ordinary word-list searches do not need this inspection.
    private int isolatedScopeSupport;
    private int isolatedByteScopeSupport;

    internal LegacyRowBatchMatcher(IReadOnlyList<RuleCondition> rows, bool matchCase,
        CancellationToken cancellationToken = default, Search.Engine.MatchSource metadataSources = Search.Engine.MatchSource.None,
        ContentLineRange? bodyLines = null, Func<Stream>? openDenseScratch = null,
        long maximumDenseScratchBytes = 512L * 1024 * 1024, bool allowExpandedLegacy = false)
    {
        ArgumentNullException.ThrowIfNull(rows);
        this.openDenseScratch = openDenseScratch ?? LineEvidenceScratch.Open;
        if (maximumDenseScratchBytes < 20) throw new ArgumentOutOfRangeException(nameof(maximumDenseScratchBytes));
        this.maximumDenseScratchBytes = maximumDenseScratchBytes;
        if (rows.Count is < 1 or > LegacyRowCounting.MaximumRows) throw new ArgumentOutOfRangeException(nameof(rows));
        isolatedScopeSupport = metadataSources == Search.Engine.MatchSource.None ? 0 : -1;
        isolatedByteScopeSupport = isolatedScopeSupport;
        isolatedRows = new RuleCondition[rows.Count];
        for (var index = 0; index < isolatedRows.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            isolatedRows[index] = allowExpandedLegacy ? RuleTemplates.CopyExpandedLegacy(rows[index]) : RuleTemplates.CopyPreviousBudget(rows[index]);
        }
        var compiled = new List<CompiledCondition>((isolatedRows.Length + BatchSize - 1) / BatchSize);
        var counts = new List<int>(compiled.Capacity);
        for (var start = 0; start < isolatedRows.Length; start += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(BatchSize, isolatedRows.Length - start);
            var inputs = new ConditionInput[count];
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = isolatedRows[start + index];
                ArgumentNullException.ThrowIfNull(row);
                if (row.IncludeFileName || row.IncludeFolderPath || row.Type == ConditionType.FileHash)
                    throw new ArgumentException("逐行计数只支持正文条件。", nameof(rows));
                // These root conditions inspect body positions only; other row types
                // may still use the enclosing rule's file-name and folder scopes.
                var rowMetadata = row.Type is ConditionType.Near or ConditionType.LineRange or ConditionType.VisualPattern
                    ? Search.Engine.MatchSource.None : metadataSources;
                inputs[index] = new(RuleTemplates.ToEngine(row with { BodyLines = bodyLines }, allowExpandedLegacy), matchCase, rowMetadata);
            }
            cancellationToken.ThrowIfCancellationRequested();
            AddBatch(inputs);
        }
        batches = compiled.ToArray();
        batchRows = counts.ToArray();

        void AddBatch(ConditionInput[] inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                compiled.Add(CompiledCondition.CompileMany(inputs, requireAll: false, LineEvidenceScratch.Open, cancellationToken, allowExpandedLegacy));
                counts.Add(inputs.Length);
            }
            catch (FuzzyCapacityExceededException) when (inputs.Length > 1)
            {
                var middle = inputs.Length / 2;
                AddBatch(inputs[..middle]);
                AddBatch(inputs[middle..]);
            }
        }
    }

    private static bool SupportsIsolatedLine(RuleCondition row, CancellationToken token, bool byteLayoutConfirmed)
    {
        var pending = new Stack<RuleCondition>(); pending.Push(row);
        var visited = new HashSet<RuleCondition>(ReferenceEqualityComparer.Instance);
        while (pending.TryPop(out var item))
        {
            token.ThrowIfCancellationRequested();
            if (!visited.Add(item)) continue;
            if (visited.Count > 2048) return false;
            if (item.BodyLines is not null || item.BodyLineByLine || item.LegacyLineLength is not null && !byteLayoutConfirmed || item.Children is null) return false;
            foreach (var child in item.Children) { if (child is null) return false; pending.Push(child); }
        }
        return true;
    }

    private static bool ValidateByteOrigin(LegacyTextByteLayout layout, long? origin, bool hasCrLf)
    {
        if (origin is null && layout == LegacyTextByteLayout.None && !hasCrLf) return false;
        if (origin is null or < 0 || layout is not (LegacyTextByteLayout.Utf8WithMark or LegacyTextByteLayout.Utf16WithMark) ||
            layout == LegacyTextByteLayout.Utf16WithMark && origin.Value % 2 != 0)
            throw new ArgumentException("正文的原始字节位置无法确认。");
        return true;
    }

    private static TextReader OpenIsolatedLine(ReadOnlyMemory<char> line, LegacyTextByteLayout layout, long? origin, bool hasCrLf) =>
        origin is null ? new MemoryLineReader(line) : new IsolatedLineReader(line, layout, origin.Value, hasCrLf);

    private class MemoryLineReader(ReadOnlyMemory<char> line) : TextReader
    {
        private int position;
        public override int Read(char[] buffer, int index, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return Read(buffer.AsSpan(index, count));
        }
        public override int Read(Span<char> buffer)
        {
            var count = Math.Min(buffer.Length, line.Length - position);
            line.Span.Slice(position, count).CopyTo(buffer);
            position += count;
            return count;
        }
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
    }

    private sealed class IsolatedLineReader(ReadOnlyMemory<char> line, LegacyTextByteLayout layout, long origin, bool hasCrLf)
        : MemoryLineReader(line), ILegacyTextByteOriginReader
    {
        public LegacyTextByteLayout LegacyByteLayout => layout;
        public long LegacyByteOrigin => origin;
        public long LegacyLineCharacters => line.Length;
        public bool LegacyLineHasCrLf => hasCrLf;
    }

    internal Task<(MatchDecision Decision, MatchOccurrence[] Occurrences)?> EvaluateIsolatedLineAsync(
        string line, long sourceOffset, long sourceLine, bool requireAll, int maximumPositions, TextLineBreaks lineBreaks,
        Func<long, int, bool>? occurrenceAllowed, CancellationToken token, Action<MatchEvaluation[]>? onInsufficientEvidence = null,
        LegacyTextByteLayout byteLayout = LegacyTextByteLayout.None, long? byteOrigin = null, bool hasCrLf = false,
        bool captureAllDecisions = false)
    {
        ArgumentNullException.ThrowIfNull(line);
        return EvaluateIsolatedLineAsync(line.AsMemory(), sourceOffset, sourceLine, requireAll, maximumPositions, lineBreaks,
            occurrenceAllowed, token, onInsufficientEvidence, byteLayout, byteOrigin, hasCrLf, captureAllDecisions);
    }

    internal async Task<(MatchDecision Decision, MatchOccurrence[] Occurrences)?> EvaluateIsolatedLineAsync(
        ReadOnlyMemory<char> line, long sourceOffset, long sourceLine, bool requireAll, int maximumPositions, TextLineBreaks lineBreaks,
        Func<long, int, bool>? occurrenceAllowed, CancellationToken token, Action<MatchEvaluation[]>? onInsufficientEvidence = null,
        LegacyTextByteLayout byteLayout = LegacyTextByteLayout.None, long? byteOrigin = null, bool hasCrLf = false,
        bool captureAllDecisions = false)
    {
        if (sourceOffset < 0 || line.Length > long.MaxValue - sourceOffset)
            throw new ArgumentOutOfRangeException(nameof(sourceOffset));
        if (sourceLine < 1) throw new ArgumentOutOfRangeException(nameof(sourceLine));
        if (maximumPositions is < 1 or > MaximumBatchEvidence) throw new ArgumentOutOfRangeException(nameof(maximumPositions));
        token.ThrowIfCancellationRequested();
        if (!SupportsIsolatedSource(byteLayout, byteOrigin, hasCrLf, token)) return null;
        for (var index = 0; index < line.Length; index++)
        {
            if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
            if (lineBreaks.IsSeparatorAt(line.Span, index, previousCr: false))
                throw new ArgumentException("逐行匹配输入不能包含正文行分隔符。", nameof(line));
        }
        return await EvaluateIsolatedCoreAsync(() => OpenIsolatedLine(line, byteLayout, byteOrigin, hasCrLf), line.Length,
            sourceOffset, sourceLine, requireAll, maximumPositions, lineBreaks, occurrenceAllowed, token, onInsufficientEvidence,
            captureAllDecisions).ConfigureAwait(false);
    }

    private bool SupportsIsolatedSource(LegacyTextByteLayout byteLayout, long? byteOrigin, bool hasCrLf, CancellationToken token)
    {
        var confirmed = ValidateByteOrigin(byteLayout, byteOrigin, hasCrLf);
        var support = confirmed ? Volatile.Read(ref isolatedByteScopeSupport) : Volatile.Read(ref isolatedScopeSupport);
        if (support != 0) return support > 0;
        support = isolatedRows.All(row => SupportsIsolatedLine(row, token, confirmed)) ? 1 : -1;
        if (confirmed) Interlocked.CompareExchange(ref isolatedByteScopeSupport, support, 0);
        else Interlocked.CompareExchange(ref isolatedScopeSupport, support, 0);
        return support > 0;
    }

    // A sealed encrypted snapshot permits bounded-memory replay across row batches.
    internal async Task<(MatchDecision Decision, MatchOccurrence[] Occurrences)?> EvaluateIsolatedReplayAsync(
        LegacyEncryptedSnapshot snapshot, int lineLength, long sourceOffset, long sourceLine, bool requireAll,
        int maximumPositions, TextLineBreaks lineBreaks, Func<long, int, bool>? occurrenceAllowed, CancellationToken token,
        Action<MatchEvaluation[]>? onInsufficientEvidence = null, LegacyTextByteLayout byteLayout = LegacyTextByteLayout.None,
        long? byteOrigin = null, bool hasCrLf = false, bool captureAllDecisions = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (lineLength < 0 || sourceOffset < 0 || lineLength > long.MaxValue - sourceOffset) throw new ArgumentOutOfRangeException(nameof(lineLength));
        if (sourceLine < 1) throw new ArgumentOutOfRangeException(nameof(sourceLine));
        if (maximumPositions is < 1 or > MaximumBatchEvidence) throw new ArgumentOutOfRangeException(nameof(maximumPositions));
        token.ThrowIfCancellationRequested();
        if (!SupportsIsolatedSource(byteLayout, byteOrigin, hasCrLf, token)) return null;
        using (var validation = snapshot.OpenReader())
        {
            var buffer = new char[8192];
            var seen = 0;
            var pendingCr = false;
            while (true)
            {
                var read = await validation.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (read == 0) break;
                if (read > lineLength - seen) throw new InvalidDataException("逐行快照长度不一致。");
                seen += read;
                for (var index = 0; index < read; index++)
                {
                    if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
                    var value = buffer[index];
                    if (pendingCr && (value == '\n' || !lineBreaks.IgnoreCarriageReturn) ||
                        value == '\n' && !lineBreaks.IgnoreLineFeed)
                        throw new InvalidDataException("逐行快照包含正文行分隔符。");
                    pendingCr = value == '\r';
                }
            }
            if (seen != lineLength || pendingCr && !lineBreaks.IgnoreCarriageReturn)
                throw new InvalidDataException("逐行快照长度或行分隔符不一致。");
        }
        return await EvaluateIsolatedCoreAsync(() => OpenIsolatedReplay(snapshot, lineLength, byteLayout, byteOrigin, hasCrLf), lineLength,
            sourceOffset, sourceLine, requireAll, maximumPositions, lineBreaks, occurrenceAllowed, token, onInsufficientEvidence,
            captureAllDecisions).ConfigureAwait(false);
    }

    private static TextReader OpenIsolatedReplay(LegacyEncryptedSnapshot snapshot, int lineLength,
        LegacyTextByteLayout layout, long? origin, bool hasCrLf)
    {
        var reader = snapshot.OpenReader();
        return origin is null ? reader : new IsolatedReplayReader(reader, lineLength, layout, origin.Value, hasCrLf);
    }

    private sealed class IsolatedReplayReader(TextReader inner, int length, LegacyTextByteLayout layout, long origin, bool hasCrLf)
        : TextReader, ILegacyTextByteOriginReader
    {
        public LegacyTextByteLayout LegacyByteLayout => layout;
        public long LegacyByteOrigin => origin;
        public long LegacyLineCharacters => length;
        public bool LegacyLineHasCrLf => hasCrLf;
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken token = default) => inner.ReadAsync(buffer, token);
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    // All batch results stay provisional until each full source replay is confirmed.
    internal async Task<(MatchDecision Decision, MatchOccurrence[] Occurrences)?> EvaluateIsolatedSourceRangeAsync(
        LegacySharedReplay source, int lineLength, long sourceOffset, long sourceLine, bool requireAll,
        int maximumPositions, TextLineBreaks lineBreaks, Func<long, int, bool>? occurrenceAllowed, CancellationToken token,
        Action<MatchEvaluation[]>? onInsufficientEvidence = null, LegacyTextByteLayout byteLayout = LegacyTextByteLayout.None,
        long? byteOrigin = null, bool hasCrLf = false, bool captureAllDecisions = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (lineLength < 0 || sourceOffset < 0 || lineLength > long.MaxValue - sourceOffset)
            throw new ArgumentOutOfRangeException(nameof(lineLength));
        if (sourceLine < 1) throw new ArgumentOutOfRangeException(nameof(sourceLine));
        if (maximumPositions is < 1 or > MaximumBatchEvidence) throw new ArgumentOutOfRangeException(nameof(maximumPositions));
        token.ThrowIfCancellationRequested();
        if (!SupportsIsolatedSource(byteLayout, byteOrigin, hasCrLf, token)) return null;
        Task<LegacySharedReplay.VerifiedRange> Open(CancellationToken cancellation) =>
            source.OpenVerifiedRangeAsync(sourceOffset, lineLength, byteOrigin, hasCrLf, cancellation);
        await using (var range = await Open(token).ConfigureAwait(false))
        {
            var buffer = new char[8192];
            var pendingCr = false;
            try
            {
                while (true)
                {
                    var read = await range.Reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                    if (read == 0) break;
                    for (var index = 0; index < read; index++)
                    {
                        if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
                        var value = buffer[index];
                        if (pendingCr && (value == '\n' || !lineBreaks.IgnoreCarriageReturn) ||
                            value == '\n' && !lineBreaks.IgnoreLineFeed)
                            throw new InvalidDataException("逐行重读包含正文行分隔符。");
                        pendingCr = value == '\r';
                    }
                }
                if (pendingCr && !lineBreaks.IgnoreCarriageReturn) throw new InvalidDataException("逐行重读包含正文行分隔符。");
                await range.ConfirmAsync(token).ConfigureAwait(false);
            }
            finally { Array.Clear(buffer); }
        }
        return await EvaluateIsolatedCoreAsync(null, lineLength, sourceOffset, sourceLine, requireAll, maximumPositions,
            lineBreaks, occurrenceAllowed, token, onInsufficientEvidence, captureAllDecisions, Open).ConfigureAwait(false);
    }

    private async Task<(MatchDecision Decision, MatchOccurrence[] Occurrences)?> EvaluateIsolatedCoreAsync(
        Func<TextReader>? openLine, int lineLength, long sourceOffset, long sourceLine, bool requireAll, int maximumPositions,
        TextLineBreaks lineBreaks, Func<long, int, bool>? occurrenceAllowed, CancellationToken token,
        Action<MatchEvaluation[]>? onInsufficientEvidence, bool captureAllDecisions,
        Func<CancellationToken, Task<LegacySharedReplay.VerifiedRange>>? openVerified = null)
    {
        var results = new MatchEvaluation[batches.Length];
        for (var index = 0; index < batches.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            await using var verified = openVerified is null ? null : await openVerified(token).ConfigureAwait(false);
            using var reader = verified?.Reader ?? openLine!();
            results[index] = await batches[index].EvaluateIsolatedLineAsync(reader, sourceLine, maximumPositions,
                occurrenceAllowed is null ? null : (offset, length) => occurrenceAllowed(checked(sourceOffset + offset), length),
                lineBreaks, token).ConfigureAwait(false);
            if (verified is not null) await verified.ConfirmAsync(token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        if (results.Any(result => !result.CountComplete || result.Rules.Any(row => !row.CountComplete || row.Decision == MatchDecision.Undetermined)))
            return null;
        var group = LegacyPerLineDecision.CombineBatches(results, requireAll, out var complete);
        if (!complete) return null;
        if (captureAllDecisions) onInsufficientEvidence?.Invoke(results);
        if (group == MatchDecision.NotMatched) return (group, []);
        for (var index = 0; index < results.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var result = results[index];
            if (result.Count == result.Occurrences.Count) continue;
            ulong selected = 0;
            for (var row = 0; row < result.Rules.Count; row++)
                if (result.Rules[row].Decision == MatchDecision.Matched) selected |= 1UL << row;
            if (selected == 0)
            {
                results[index] = result with { Count = 0, Occurrences = [] };
                continue;
            }
            var all = result.Rules.Count == 64 ? ulong.MaxValue : (1UL << result.Rules.Count) - 1;
            if (selected == all) continue;
            await using var verified = openVerified is null ? null : await openVerified(token).ConfigureAwait(false);
            using var reader = verified?.Reader ?? openLine!();
            var filtered = await batches[index].EvaluateIsolatedLineAsync(reader, sourceLine, maximumPositions,
                occurrenceAllowed is null ? null : (offset, length) => occurrenceAllowed(checked(sourceOffset + offset), length),
                lineBreaks, token, selected).ConfigureAwait(false);
            if (verified is not null) await verified.ConfirmAsync(token).ConfigureAwait(false);
            if (!filtered.CountComplete) return null;
            results[index] = filtered with { Rules = result.Rules };
        }
        token.ThrowIfCancellationRequested();
        if (LegacyPerLineEvidence.TryMerge(results, requireAll, sourceOffset, lineLength, maximumPositions,
            out var decision, out var occurrences, token)) return (decision, occurrences);
        token.ThrowIfCancellationRequested();
        if (!captureAllDecisions) onInsufficientEvidence?.Invoke(results);
        return null;
    }

    // Term slots are local to each batch; the caller must assign report identities.
    internal Task<MatchDecision?> StreamIsolatedLineTermsAsync(string line, long sourceOffset, long sourceLine,
        bool requireAll, TextLineBreaks lineBreaks, Func<long, int, bool>? occurrenceAllowed,
        Action<long, int, int, ConfiguredMatchTerm, ulong, string, int> observe, CancellationToken token,
        LegacyTextByteLayout byteLayout = LegacyTextByteLayout.None, long? byteOrigin = null, bool hasCrLf = false)
    {
        ArgumentNullException.ThrowIfNull(line);
        return StreamIsolatedLineTermsAsync(line.AsMemory(), sourceOffset, sourceLine, requireAll, lineBreaks, occurrenceAllowed,
            observe, token, byteLayout, byteOrigin, hasCrLf);
    }

    internal async Task<MatchDecision?> StreamIsolatedLineTermsAsync(ReadOnlyMemory<char> line, long sourceOffset, long sourceLine,
        bool requireAll, TextLineBreaks lineBreaks, Func<long, int, bool>? occurrenceAllowed,
        Action<long, int, int, ConfiguredMatchTerm, ulong, string, int> observe, CancellationToken token,
        LegacyTextByteLayout byteLayout = LegacyTextByteLayout.None, long? byteOrigin = null, bool hasCrLf = false)
    {
        ArgumentNullException.ThrowIfNull(observe);
        MatchEvaluation[]? decisions = null;
        _ = await EvaluateIsolatedLineAsync(line, sourceOffset, sourceLine, requireAll, 1, lineBreaks, occurrenceAllowed,
            token, value => decisions = value, byteLayout, byteOrigin, hasCrLf, captureAllDecisions: true).ConfigureAwait(false);
        if (decisions is null) return null;
        return await StreamIsolatedTermsCoreAsync(() => OpenIsolatedLine(line, byteLayout, byteOrigin, hasCrLf), line.Length,
            sourceOffset, sourceLine, requireAll, lineBreaks, occurrenceAllowed, decisions, observe, token).ConfigureAwait(false);
    }

    internal async Task<MatchDecision?> StreamIsolatedReplayTermsAsync(LegacyEncryptedSnapshot snapshot, int lineLength,
        long sourceOffset, long sourceLine, bool requireAll, TextLineBreaks lineBreaks, Func<long, int, bool>? occurrenceAllowed,
        Action<long, int, int, ConfiguredMatchTerm, ulong, string, int> observe, CancellationToken token,
        LegacyTextByteLayout byteLayout = LegacyTextByteLayout.None, long? byteOrigin = null, bool hasCrLf = false)
    {
        ArgumentNullException.ThrowIfNull(observe);
        MatchEvaluation[]? decisions = null;
        _ = await EvaluateIsolatedReplayAsync(snapshot, lineLength, sourceOffset, sourceLine, requireAll, 1, lineBreaks,
            occurrenceAllowed, token, value => decisions = value, byteLayout, byteOrigin, hasCrLf, captureAllDecisions: true).ConfigureAwait(false);
        if (decisions is null) return null;
        return await StreamIsolatedTermsCoreAsync(() => OpenIsolatedReplay(snapshot, lineLength, byteLayout, byteOrigin, hasCrLf), lineLength,
            sourceOffset, sourceLine, requireAll, lineBreaks, occurrenceAllowed, decisions, observe, token).ConfigureAwait(false);
    }

    // Callbacks remain provisional until this method and its enclosing source both succeed.
    internal async Task<MatchDecision?> StreamIsolatedSourceRangeTermsAsync(LegacySharedReplay source, int lineLength,
        long sourceOffset, long sourceLine, bool requireAll, TextLineBreaks lineBreaks, Func<long, int, bool>? occurrenceAllowed,
        Action<long, int, int, ConfiguredMatchTerm, ulong, string, int> observe, CancellationToken token,
        LegacyTextByteLayout byteLayout = LegacyTextByteLayout.None, long? byteOrigin = null, bool hasCrLf = false)
    {
        ArgumentNullException.ThrowIfNull(observe);
        MatchEvaluation[]? decisions = null;
        _ = await EvaluateIsolatedSourceRangeAsync(source, lineLength, sourceOffset, sourceLine, requireAll, 1, lineBreaks,
            occurrenceAllowed, token, value => decisions = value, byteLayout, byteOrigin, hasCrLf, captureAllDecisions: true).ConfigureAwait(false);
        if (decisions is null) return null;
        return await StreamIsolatedTermsCoreAsync(null, lineLength, sourceOffset, sourceLine, requireAll, lineBreaks,
            occurrenceAllowed, decisions, observe, token,
            cancellation => source.OpenVerifiedRangeAsync(sourceOffset, lineLength, byteOrigin, hasCrLf, cancellation)).ConfigureAwait(false);
    }

    private async Task<MatchDecision?> StreamIsolatedTermsCoreAsync(Func<TextReader>? openLine, int lineLength,
        long sourceOffset, long sourceLine, bool requireAll, TextLineBreaks lineBreaks, Func<long, int, bool>? occurrenceAllowed,
        IReadOnlyList<MatchEvaluation> decisions, Action<long, int, int, ConfiguredMatchTerm, ulong, string, int> observe,
        CancellationToken token, Func<CancellationToken, Task<LegacySharedReplay.VerifiedRange>>? openVerified = null)
    {
        var group = LegacyPerLineDecision.CombineBatches(decisions, requireAll, out var complete);
        if (!complete || group != MatchDecision.Matched) return complete ? group : null;
        for (var index = 0; index < batches.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            ulong selected = 0;
            for (var row = 0; row < batchRows[index]; row++)
                if (decisions[index].Rules[row].Decision == MatchDecision.Matched) selected |= 1UL << row;
            if (selected != 0)
            {
                var batchIndex = index;
                await using var verified = openVerified is null ? null : await openVerified(token).ConfigureAwait(false);
                using var reader = verified?.Reader ?? openLine!();
                var replay = await batches[index].EvaluateTermEvidenceAsync(reader, (_, _, _, _, _) => { },
                    (offset, length, term, roots, block, start) =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (offset < 0 || length < 1 || offset > lineLength - length || start < 0 || start > block.Length - length ||
                            roots == 0 || (roots & ~selected) != 0) throw new InvalidDataException("逐行关键词位置无法确认。");
                        observe(checked(sourceOffset + offset), length, batchIndex, term, roots, block, start);
                    }, token, occurrenceAllowed: occurrenceAllowed is null ? null :
                        (offset, length) => occurrenceAllowed(checked(sourceOffset + offset), length),
                    activeRoots: selected, lineBreaks: lineBreaks, initialLine: sourceLine, isolatedLine: true).ConfigureAwait(false);
                if (verified is not null) await verified.ConfirmAsync(token).ConfigureAwait(false);
                if (!replay.CountComplete || replay.Rules.Count != batchRows[index] ||
                    Enumerable.Range(0, batchRows[index]).Any(row => (selected & (1UL << row)) != 0 &&
                        replay.Rules[row] != decisions[index].Rules[row])) return null;
            }
        }
        token.ThrowIfCancellationRequested();
        return group;
    }

    // Spill only offsets and row masks; callers keep every emitted position provisional.
    internal Task<MatchDecision?> StreamDenseIsolatedLineAsync(ReadOnlyMemory<char> line, long sourceOffset, long sourceLine,
        bool requireAll, TextLineBreaks lineBreaks, Func<long, int, bool>? occurrenceAllowed,
        Action<MatchOccurrence> observe, Func<long, int, bool> captureNeeded, Action countOnly,
        IReadOnlyList<MatchEvaluation> decisions, CancellationToken token,
        LegacyTextByteLayout byteLayout = LegacyTextByteLayout.None, long? byteOrigin = null, bool hasCrLf = false,
        Action<long, int>? observePosition = null)
    {
        return StreamDenseIsolatedCoreAsync(() => OpenIsolatedLine(line, byteLayout, byteOrigin, hasCrLf), line.Length,
            (offset, length, _) => Task.FromResult(line.Slice((int)offset, length).ToString()), line, sourceOffset, sourceLine,
            requireAll, lineBreaks, occurrenceAllowed, observe, captureNeeded, countOnly, decisions, token, byteLayout, byteOrigin, hasCrLf,
            observePosition: observePosition);
    }

    // The snapshot and decisions must come from the preceding validated replay of this line.
    internal async Task<MatchDecision?> StreamDenseIsolatedReplayAsync(LegacyEncryptedSnapshot snapshot, int lineLength,
        long sourceOffset, long sourceLine, bool requireAll, TextLineBreaks lineBreaks, Func<long, int, bool>? occurrenceAllowed,
        Action<MatchOccurrence> observe, Func<long, int, bool> captureNeeded, Action countOnly,
        IReadOnlyList<MatchEvaluation> decisions, CancellationToken token,
        LegacyTextByteLayout byteLayout = LegacyTextByteLayout.None, long? byteOrigin = null, bool hasCrLf = false,
        Action<long, int>? observePosition = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (lineLength < 0 || sourceOffset < 0 || lineLength > long.MaxValue - sourceOffset || sourceLine < 1)
            throw new ArgumentOutOfRangeException(nameof(lineLength));
        using var cursor = new SnapshotWordCursor(snapshot);
        return await StreamDenseIsolatedCoreAsync(() => OpenIsolatedReplay(snapshot, lineLength, byteLayout, byteOrigin, hasCrLf), lineLength,
            cursor.ReadAsync, null,
            sourceOffset, sourceLine, requireAll, lineBreaks, occurrenceAllowed, observe, captureNeeded, countOnly,
            decisions, token, byteLayout, byteOrigin, hasCrLf, observePosition: observePosition).ConfigureAwait(false);
    }

    // Decisions must come from the validated range evaluation of this same source.
    // All observed positions remain provisional until this method succeeds.
    internal async Task<MatchDecision?> StreamDenseIsolatedSourceRangeAsync(LegacySharedReplay source, int lineLength,
        long sourceOffset, long sourceLine, bool requireAll, TextLineBreaks lineBreaks, Func<long, int, bool>? occurrenceAllowed,
        Action<MatchOccurrence> observe, Func<long, int, bool> captureNeeded, Action countOnly,
        IReadOnlyList<MatchEvaluation> decisions, CancellationToken token,
        LegacyTextByteLayout byteLayout = LegacyTextByteLayout.None, long? byteOrigin = null, bool hasCrLf = false,
        Action<long, int>? observePosition = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (lineLength < 0 || sourceOffset < 0 || lineLength > long.MaxValue - sourceOffset || sourceLine < 1)
            throw new ArgumentOutOfRangeException(nameof(lineLength));
        await using var cursor = new SourceRangeWordCursor(source, sourceOffset, lineLength, byteOrigin, hasCrLf);
        var result = await StreamDenseIsolatedCoreAsync(null, lineLength, cursor.ReadAsync, null,
            sourceOffset, sourceLine, requireAll, lineBreaks, occurrenceAllowed, observe, captureNeeded, countOnly,
            decisions, token, byteLayout, byteOrigin, hasCrLf,
            cancellation => source.OpenVerifiedRangeAsync(sourceOffset, lineLength, byteOrigin, hasCrLf, cancellation), observePosition).ConfigureAwait(false);
        if (result is not null) await cursor.CompleteAsync(token).ConfigureAwait(false);
        return result;
    }

    private sealed class SourceRangeWordCursor(LegacySharedReplay source, long sourceOffset, int lineLength,
        long? byteOrigin, bool hasCrLf) : IAsyncDisposable
    {
        private LegacySharedReplay.VerifiedRange? range;
        private long position, cachedOffset;
        private string? cachedWord;
        private readonly char[] buffer = new char[8192];

        internal async Task<string> ReadAsync(long offset, int length, CancellationToken token)
        {
            if (offset < 0 || length < 1 || offset > lineLength - length) throw new InvalidDataException("逐行位置无法确认。");
            if (range is not null && offset < position && (cachedWord is null || offset < cachedOffset))
            {
                await CompleteAsync(token).ConfigureAwait(false);
                await range.DisposeAsync().ConfigureAwait(false); range = null; position = 0; cachedWord = null;
            }
            range ??= await source.OpenVerifiedRangeAsync(sourceOffset, lineLength, byteOrigin, hasCrLf, token).ConfigureAwait(false);
            var result = new char[length];
            try
            {
                var filled = 0;
                if (offset < position && cachedWord is not null)
                {
                    var index = checked((int)(offset - cachedOffset));
                    var available = Math.Min(length, cachedWord.Length - index);
                    cachedWord.AsSpan(index, available).CopyTo(result);
                    filled = available;
                    if (filled == length) return new string(result);
                }
                while (position < offset)
                {
                    var read = await range.Reader.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, offset - position)), token).ConfigureAwait(false);
                    if (read == 0) throw new InvalidDataException("逐行重读位置不完整。");
                    position += read;
                }
                while (filled < result.Length)
                {
                    var read = await range.Reader.ReadAsync(result.AsMemory(filled), token).ConfigureAwait(false);
                    if (read == 0) throw new InvalidDataException("逐行重读位置不完整。");
                    filled += read; position += read;
                }
                cachedOffset = offset; cachedWord = new string(result);
                return cachedWord;
            }
            finally { Array.Clear(result); }
        }

        internal async Task CompleteAsync(CancellationToken token)
        {
            if (range is null) return;
            while (await range.Reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) != 0) { }
            await range.ConfirmAsync(token).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            cachedWord = null; Array.Clear(buffer);
            if (range is not null) await range.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class SnapshotWordCursor(LegacyEncryptedSnapshot snapshot) : IDisposable
    {
        private TextReader? reader;
        private long position;
        private long cachedOffset;
        private string? cachedWord;
        private readonly char[] buffer = new char[8192];

        internal async Task<string> ReadAsync(long offset, int length, CancellationToken token)
        {
            if (reader is null || offset < position && (cachedWord is null || offset < cachedOffset))
            {
                reader?.Dispose();
                reader = snapshot.OpenReader();
                position = 0;
                cachedWord = null;
            }
            var result = new char[length];
            var filled = 0;
            if (offset < position && cachedWord is not null)
            {
                var index = checked((int)(offset - cachedOffset));
                var available = Math.Min(length, cachedWord.Length - index);
                cachedWord.AsSpan(index, available).CopyTo(result);
                filled = available;
                if (filled == length) return new string(result);
            }
            while (position < offset)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, offset - position)), token).ConfigureAwait(false);
                if (read == 0) throw new InvalidDataException("逐行快照位置不完整。");
                position += read;
            }
            while (filled < result.Length)
            {
                var read = await reader.ReadAsync(result.AsMemory(filled), token).ConfigureAwait(false);
                if (read == 0) throw new InvalidDataException("逐行快照位置不完整。");
                filled += read;
                position += read;
            }
            cachedOffset = offset;
            cachedWord = new string(result);
            return cachedWord;
        }
        public void Dispose() { cachedWord = null; Array.Clear(buffer); reader?.Dispose(); }
    }

    private async Task<MatchDecision?> StreamDenseIsolatedCoreAsync(Func<TextReader>? openLine, int lineLength,
        Func<long, int, CancellationToken, Task<string>> readWord, ReadOnlyMemory<char>? original, long sourceOffset, long sourceLine,
        bool requireAll, TextLineBreaks lineBreaks, Func<long, int, bool>? occurrenceAllowed,
        Action<MatchOccurrence> observe, Func<long, int, bool> captureNeeded, Action countOnly,
        IReadOnlyList<MatchEvaluation> decisions, CancellationToken token,
        LegacyTextByteLayout byteLayout, long? byteOrigin, bool hasCrLf,
        Func<CancellationToken, Task<LegacySharedReplay.VerifiedRange>>? openVerified = null,
        Action<long, int>? observePosition = null)
    {
        ArgumentNullException.ThrowIfNull(observe);
        ArgumentNullException.ThrowIfNull(captureNeeded);
        ArgumentNullException.ThrowIfNull(countOnly);
        ArgumentNullException.ThrowIfNull(decisions);
        var byteLayoutConfirmed = ValidateByteOrigin(byteLayout, byteOrigin, hasCrLf);
        if (byteLayoutConfirmed ? Volatile.Read(ref isolatedByteScopeSupport) != 1 : Volatile.Read(ref isolatedScopeSupport) != 1) return null;
        if (decisions.Count != batches.Length) throw new ArgumentException("词表行判断批次无效。", nameof(decisions));
        for (var index = 0; index < batches.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (decisions[index] is null || !decisions[index].CountComplete || decisions[index].Rules.Count != batchRows[index] ||
                decisions[index].Rules.Any(row => !row.CountComplete || row.Decision == MatchDecision.Undetermined)) return null;
        }
        var group = LegacyPerLineDecision.CombineBatches(decisions, requireAll, out var complete);
        if (!complete || group != MatchDecision.Matched) return complete ? group : null;
        var selectedMasks = new ulong[batches.Length];
        var activeBatch = -1;
        var activeBatchStart = 0;
        var batchOffset = 0;
        for (var index = 0; index < batches.Length; index++)
        {
            for (var row = 0; row < batchRows[index]; row++)
                if (decisions[index].Rules[row].Decision == MatchDecision.Matched && decisions[index].Rules[row].Count > 0)
                    selectedMasks[index] |= 1UL << row;
            if (selectedMasks[index] != 0)
            {
                if (activeBatch == -1) { activeBatch = index; activeBatchStart = batchOffset; }
                else activeBatch = -2;
            }
            batchOffset += batchRows[index];
        }
        if (activeBatch == -1) return group;
        if (activeBatch >= 0)
        {
            var selected = selectedMasks[activeBatch];
            var originalRowStart = activeBatchStart;
            long observed = 0;
            await using var verified = openVerified is null ? null : await openVerified(token).ConfigureAwait(false);
            using var reader = verified?.Reader ?? openLine!();
            var replay = await batches[activeBatch].EvaluateIsolatedLineEvidenceAsync(reader, sourceLine, selected,
                (offset, length, roots, block, start) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (offset < 0 || length < 1 || offset > lineLength - length || start < 0 || start > block.Length - length ||
                        roots == 0 || (roots & ~selected) != 0 ||
                        original is { } source && !source.Span.Slice((int)offset, length).SequenceEqual(block.AsSpan(start, length)))
                        throw new InvalidDataException("逐行匹配位置无法确认。");
                    if (observePosition is not null) observePosition(checked(sourceOffset + offset), length);
                    else if (captureNeeded(checked(sourceOffset + offset), length))
                    {
                        var rows = new List<int>();
                        while (roots != 0)
                        {
                            rows.Add(originalRowStart + System.Numerics.BitOperations.TrailingZeroCount(roots));
                            roots &= roots - 1;
                        }
                        observe(new MatchOccurrence(checked(sourceOffset + offset), length, block.Substring(start, length))
                            { RuleIndexes = rows.ToArray() });
                    }
                    else countOnly();
                    observed = checked(observed + 1);
                }, occurrenceAllowed is null ? null : (offset, length) => occurrenceAllowed(checked(sourceOffset + offset), length),
                lineBreaks, token).ConfigureAwait(false);
            if (verified is not null) await verified.ConfirmAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!replay.CountComplete || replay.Count != observed || replay.Rules.Count != batchRows[activeBatch] ||
                Enumerable.Range(0, batchRows[activeBatch]).Any(row => (selected & (1UL << row)) != 0 &&
                    (!replay.Rules[row].CountComplete || replay.Rules[row].Decision != decisions[activeBatch].Rules[row].Decision))) return null;
            return group;
        }
        var streams = new List<(Stream Stream, int Start, ulong Selected)>();
        long scratchBytes = 0;
        Exception? failure = null;
        try
        {
            var rowStart = 0;
            for (var index = 0; index < batches.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var selected = selectedMasks[index];
                if (selected != 0)
                {
                    var stream = openDenseScratch() ?? throw new IOException("无法创建逐行匹配临时文件。");
                    streams.Add((stream, rowStart, selected));
                    if (!stream.CanRead || !stream.CanWrite || !stream.CanSeek || stream.Length != 0 || stream.Position != 0)
                        throw new IOException("逐行匹配临时文件不可用。");
                    using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                    await using var verified = openVerified is null ? null : await openVerified(token).ConfigureAwait(false);
                    using var reader = verified?.Reader ?? openLine!();
                    long observed = 0;
                    var replay = await batches[index].EvaluateIsolatedLineEvidenceAsync(reader, sourceLine, selected,
                        (offset, length, roots, block, start) =>
                        {
                            token.ThrowIfCancellationRequested();
                            if (offset < 0 || length < 1 || offset > lineLength - length || start < 0 || start > block.Length - length ||
                                roots == 0 || (roots & ~selected) != 0 ||
                                original is { } source && !source.Span.Slice((int)offset, length).SequenceEqual(block.AsSpan(start, length)))
                                throw new InvalidDataException("逐行匹配位置无法确认。");
                            const int recordBytes = sizeof(long) + sizeof(int) + sizeof(ulong);
                            if (scratchBytes > maximumDenseScratchBytes - recordBytes)
                                throw new IOException("逐行匹配临时空间不足，无法确认完整结果。");
                            writer.Write(offset); writer.Write(length); writer.Write(roots);
                            scratchBytes += recordBytes;
                            observed = checked(observed + 1);
                        }, occurrenceAllowed is null ? null : (offset, length) => occurrenceAllowed(checked(sourceOffset + offset), length),
                        lineBreaks, token).ConfigureAwait(false);
                    if (verified is not null) await verified.ConfirmAsync(token).ConfigureAwait(false);
                    if (!replay.CountComplete || replay.Count != observed || replay.Rules.Count != batchRows[index] ||
                        Enumerable.Range(0, batchRows[index]).Any(row => (selected & (1UL << row)) != 0 &&
                            (!replay.Rules[row].CountComplete || replay.Rules[row].Decision != decisions[index].Rules[row].Decision))) return null;
                    writer.Flush();
                    if (stream.Length != checked(observed * (sizeof(long) + sizeof(int) + sizeof(ulong))))
                        throw new InvalidDataException("逐行匹配临时位置不完整。");
                    stream.Position = 0;
                }
                rowStart += batchRows[index];
            }
            var readers = streams.Select(item => new BinaryReader(item.Stream, System.Text.Encoding.UTF8, leaveOpen: true)).ToArray();
            var queue = new PriorityQueue<(int Batch, long Offset, int Length, ulong Roots), (long Offset, int Length)>();
            var previous = new (long Offset, int Length)?[readers.Length];
            for (var index = 0; index < readers.Length; index++) ReadNext(index);
            while (queue.TryDequeue(out var item, out _))
            {
                token.ThrowIfCancellationRequested();
                var rows = observePosition is null && captureNeeded(checked(sourceOffset + item.Offset), item.Length) ? new List<int>() : null;
                AddRows(item);
                ReadNext(item.Batch);
                while (queue.TryPeek(out var next, out _) && next.Offset == item.Offset && next.Length == item.Length)
                {
                    queue.Dequeue(); AddRows(next); ReadNext(next.Batch);
                }
                if (observePosition is not null) observePosition(checked(sourceOffset + item.Offset), item.Length);
                else if (rows is null) countOnly();
                else observe(new MatchOccurrence(checked(sourceOffset + item.Offset), item.Length,
                    await readWord(item.Offset, item.Length, token).ConfigureAwait(false)) { RuleIndexes = rows.Order().ToArray() });

                void AddRows((int Batch, long Offset, int Length, ulong Roots) position)
                {
                    if (rows is null) return;
                    var roots = position.Roots;
                    while (roots != 0)
                    {
                        var row = System.Numerics.BitOperations.TrailingZeroCount(roots);
                        rows.Add(streams[position.Batch].Start + row);
                        roots &= roots - 1;
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            return group;

            void ReadNext(int index)
            {
                var stream = streams[index].Stream;
                if (stream.Position == stream.Length) return;
                if (stream.Length - stream.Position < sizeof(long) + sizeof(int) + sizeof(ulong))
                    throw new InvalidDataException("逐行匹配临时位置不完整。");
                var offset = readers[index].ReadInt64(); var length = readers[index].ReadInt32(); var roots = readers[index].ReadUInt64();
                if (offset < 0 || length < 1 || offset > lineLength - length || roots == 0 ||
                    (roots & ~streams[index].Selected) != 0 || previous[index] is { } prior &&
                    (offset < prior.Offset || offset == prior.Offset && length <= prior.Length))
                    throw new InvalidDataException("逐行匹配临时位置无效或次序错误。");
                previous[index] = (offset, length);
                queue.Enqueue((index, offset, length, roots), (offset, length));
            }
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            List<Exception>? cleanup = null;
            foreach (var item in streams)
            {
                try { item.Stream.Dispose(); }
                catch (Exception error) { (cleanup ??= []).Add(error); }
            }
            if (cleanup is not null)
            {
                if (failure is not null) failure.Data["LegacyDenseScratchCleanupFailures"] = cleanup.ToArray();
                else throw new AggregateException("逐行匹配临时文件清理失败。", cleanup);
            }
        }
    }

    /// <summary>
    /// Determines rows without retaining bounded display evidence. The caller can then
    /// compile only matching rows and use the normal streaming count/navigation engine.
    /// </summary>
    internal async Task<bool[]?> SelectMatchedRowsAsync(string snapshot, MetadataText? metadata,
        Func<long, int, bool>? occurrenceAllowed, TextLineBreaks lineBreaks, LegacyTextByteLayout byteLayout, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return await SelectMatchedRowsAsync(() => new LegacyReplayReader(snapshot, null, byteLayout), metadata,
            occurrenceAllowed, lineBreaks, token).ConfigureAwait(false);
    }

    internal async Task<bool[]?> SelectMatchedRowsAsync(Func<TextReader> openSnapshot, MetadataText? metadata,
        Func<long, int, bool>? occurrenceAllowed, TextLineBreaks lineBreaks, CancellationToken token)
    {
        var decisions = await EvaluateSnapshotRowsAsync(openSnapshot, true, metadata, occurrenceAllowed, lineBreaks, token).ConfigureAwait(false);
        if (decisions is null || decisions.Any(decision => decision == MatchDecision.Undetermined)) return null;
        return decisions.Select(decision => decision == MatchDecision.Matched).ToArray();
    }

    // A fully captured extracted stream can still cover only part of its original file.
    // Keep the two states separate: partial-file row decisions must retain Unknown,
    // rather than treating the end of the captured stream as the end of the file.
    internal async Task<MatchDecision[]?> EvaluateSnapshotRowsAsync(Func<TextReader> openSnapshot, bool originalComplete,
        MetadataText? metadata, Func<long, int, bool>? occurrenceAllowed, TextLineBreaks lineBreaks, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(openSnapshot);
        token.ThrowIfCancellationRequested();
        var decisions = new MatchDecision[batchRows.Sum()];
        var start = 0;
        for (var index = 0; index < batches.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            using var reader = openSnapshot() ?? throw new IOException("正文快照不可读取。");
            var evaluated = await batches[index].EvaluateAsync(reader, complete: originalComplete, maxEvidence: 0,
                cancellationToken: token, occurrenceAllowed: occurrenceAllowed, metadata: metadata, lineBreaks: lineBreaks).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (evaluated.Rules.Count != batchRows[index] || originalComplete &&
                (!evaluated.CountComplete || evaluated.Rules.Any(row => !row.CountComplete))) return null;
            foreach (var row in evaluated.Rules) decisions[start++] = row.Decision;
        }
        token.ThrowIfCancellationRequested();
        return decisions;
    }

    // No row decision is returned until every independently reopened pass is fully confirmed.
    internal async Task<bool[]?> SelectMatchedRowsAsync(ILegacyTextReplaySource source, MetadataText? metadata,
        Func<long, int, bool>? occurrenceAllowed, TextLineBreaks lineBreaks, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        var canReplay = source.CanReplayLegacyText;
        token.ThrowIfCancellationRequested();
        if (!canReplay) throw new LegacyTextReplayUnconfirmedException();
        var selected = new bool[batchRows.Sum()];
        var start = 0;
        for (var index = 0; index < batches.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var replay = await source.OpenLegacyTextReplayAsync(token).ConfigureAwait(false);
            if (replay is null) { token.ThrowIfCancellationRequested(); throw new LegacyTextReplayUnconfirmedException(); }
            Exception? failure = null;
            try
            {
                token.ThrowIfCancellationRequested();
                var evaluated = await batches[index].EvaluateAsync(replay.Reader, complete: false, maxEvidence: 0,
                    cancellationToken: token, completionProvider: () => replay.Coverage == ReadCoverage.Complete,
                    occurrenceAllowed: occurrenceAllowed, metadata: metadata, lineBreaks: lineBreaks).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var confirmed = source.ConfirmLegacyTextReplay(replay);
                token.ThrowIfCancellationRequested();
                if (!confirmed) throw new LegacyTextReplayUnconfirmedException();
                if (!evaluated.CountComplete || evaluated.Rules.Count != batchRows[index] ||
                    evaluated.Rules.Any(row => row.Decision == MatchDecision.Undetermined || !row.CountComplete)) return null;
                foreach (var row in evaluated.Rules) selected[start++] = row.Decision == MatchDecision.Matched;
            }
            catch (Exception error) { failure = error; throw; }
            finally
            {
                try { await replay.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) when (cleanup is not OutOfMemoryException && failure is not null)
                { failure.Data["ReadCleanupFailure"] = true; failure.Data["LegacyReplayCleanup"] = cleanup; }
                catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
                { cleanup.Data["ReadCleanupFailure"] = true; throw; }
            }
        }
        token.ThrowIfCancellationRequested();
        return selected;
    }

    /// <returns>A complete position count, or null when the bounded snapshot or evidence is insufficient.</returns>
    internal async Task<long?> CountAsync(string snapshot, bool complete, int maximumPositions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if (maximumPositions < 1 || maximumPositions > MaximumBatchEvidence)
            throw new ArgumentOutOfRangeException(nameof(maximumPositions));
        if (!complete || snapshot.Length > MaximumSnapshotCharacters) return null;
        var union = new LegacyMatchedRowEvidence(batches.Length, maximumPositions);
        for (var index = 0; index < batches.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var reader = new StringReader(snapshot);
            var evaluation = await batches[index].EvaluateAsync(reader, complete: true,
                maxEvidence: MaximumBatchEvidence, cancellationToken: cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            union.AddBatch(index, evaluation);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return union.TryGetCount(out var count) ? count : null;
    }
}
