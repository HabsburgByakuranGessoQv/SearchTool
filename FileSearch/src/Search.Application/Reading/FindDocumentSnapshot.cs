using System.Text;
using Search.Contracts;

namespace Search.Application;

internal sealed class SnapshotBudgetUnavailableException : IOException { }
internal sealed class SnapshotCapacityUnavailableException : IOException { }
internal sealed class SnapshotSourceChangedException : IOException { }
internal sealed class SnapshotLayoutChangedException : IOException { }

// The matcher reads through this exact tee. It keeps raw UTF-16 code units and does not own
// the underlying session; a successful Finish is impossible until that read reached EOF.
internal sealed class SnapshotTeeReader(TextReader inner) : TextReader
{
    private readonly StringBuilder body = new();
    private bool ended, finished, faulted;
    private int active;
    public override int Peek() => throw new NotSupportedException("仅支持异步读取。");
    public override int Read() => throw new NotSupportedException("仅支持异步读取。");
    public override int Read(char[] buffer, int index, int count) => throw new NotSupportedException("仅支持异步读取。");
    public override int Read(Span<char> buffer) => throw new NotSupportedException("仅支持异步读取。");
    public override string ReadToEnd() => throw new NotSupportedException("仅支持异步读取。");
    public override string? ReadLine() => throw new NotSupportedException("仅支持异步读取。");
    public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref active, 1, 0) != 0) throw new InvalidOperationException("文档读取仍在进行。");
        try
        {
            if (finished || faulted) throw new InvalidOperationException("文档读取已结束或无法确认。");
            if (buffer.IsEmpty || ended) return 0;
            var read = await inner.ReadAsync(buffer, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (read < 0 || read > buffer.Length) throw new InvalidDataException("文档读取结果无效。");
            if (read == 0) { ended = true; return 0; }
            if (read > DocumentSnapshotSlot.MaximumCharacters - body.Length) throw new SnapshotCapacityUnavailableException();
            body.Append(buffer.Span[..read]);
            return read;
        }
        catch { faulted = true; throw; }
        finally { Volatile.Write(ref active, 0); }
    }
    public override Task<int> ReadAsync(char[] buffer, int index, int count) => ReadAsync(buffer.AsMemory(index, count)).AsTask();
    internal string Finish()
    {
        if (Interlocked.CompareExchange(ref active, 1, 0) != 0) throw new InvalidOperationException("文档读取仍在进行。");
        try
        {
            if (!ended || finished || faulted) throw new InvalidDataException("文档读取尚未完成或无法确认。");
            finished = true;
            return body.ToString();
        }
        finally { Volatile.Write(ref active, 0); }
    }
}

internal static class FindDocumentSnapshot
{
    internal sealed record RecordIdentity(Guid OwnerId, string JobId, string ItemId, long Sequence, string Path, long Size,
        DateTimeOffset Modified, string? RuleId);
    internal sealed record Captured<T>(T Match, DocumentSnapshotSlot.Identity Identity, Guid Ticket);

    // `match` must perform the existing Find scan against the supplied reader, preserving
    // its start/direction/overlap/range semantics. The same characters it consumed are captured;
    // no second parser invocation is involved. The full slot budget is reserved before `open`
    // invokes the existing local-path policy and parser. The method owns/disposes the session.
    // Production callers must compare the record and the actual source stamp (at least size
    // and modified time) before opening and again in confirmRecord after capture. The callback
    // here is only a contract, not an implementation of trusted filesystem verification.
    // Missing historical SHA never establishes that this is the historical content; equal
    // size/time alone cannot prove it either. Each reuse also needs real source verification.
    internal static async Task<Captured<T>> RunAsync<T>(DocumentSnapshotSlot slot, Guid authenticatedOwner,
        Func<string, CancellationToken, Task<ContentReadSession>> open, RecordIdentity record, LayoutDigestIdentity digestIdentity,
        string? expectedSourceHash, string? expectedProvider, string? expectedLayoutHash,
        Func<TextReader, IReadOnlyList<ContentRange>, CancellationToken, Task<T>> match,
        Func<DocumentSnapshotSlot.Identity, CancellationToken, Task<bool>> confirmRecord,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(digestIdentity);
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(confirmRecord);
        if (authenticatedOwner == Guid.Empty || record.OwnerId != authenticatedOwner) throw new UnauthorizedAccessException("预览所有者不匹配。");
        using var permit = await slot.AcquireAsync(authenticatedOwner, token).ConfigureAwait(false)
            ?? throw new SnapshotBudgetUnavailableException();
        var callerToken = token;
        try
        {
            token = permit.Token;
            var session = await open(record.Path, token).ConfigureAwait(false);
            if (session is null) throw new InvalidDataException("无法读取这个文档。");
            string text;
            DocumentSnapshotSlot.Segment[] segments;
            ContentAlternativeGroup[] alternatives;
            DocumentSnapshotSlot.Identity identity;
            T result;
            await using (session.ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (session.SourceChangedDuringRead) throw new SnapshotSourceChangedException();
                if (session.Protected || session.Provider != "document:segments-v1" || session.Coverage != ReadCoverage.Partial ||
                    digestIdentity.JobId != record.JobId || digestIdentity.ItemId != record.ItemId ||
                    digestIdentity.Sequence != record.Sequence || digestIdentity.RuleId != record.RuleId ||
                    (expectedSourceHash is null) != (expectedProvider is null))
                    throw new ArgumentException("文档预览身份无法确认。");
                var ranges = session.MatchRanges.ToArray();
                alternatives = ContentAlternativeGroup.Freeze(session.AlternativeGroups, ranges, token);
                if (ranges.Length > DocumentSnapshotSlot.MaximumRanges) throw new SnapshotCapacityUnavailableException();
                using var tee = new SnapshotTeeReader(session.Reader);
                using var layout = new NavigationLayoutReader(tee);
                result = await match(layout, ranges, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (session.SourceChangedDuringRead) throw new SnapshotSourceChangedException();
                var layoutHash = layout.Finish(session, ranges, digestIdentity, token);
                if (!session.AlternativeGroups.SequenceEqual(alternatives)) throw new InvalidDataException("文档内容关联已变化。");
                if (session.SourceChangedDuringRead) throw new SnapshotSourceChangedException();
                if (session.Protected || session.Coverage != ReadCoverage.Partial ||
                    session.Provider != "document:segments-v1" || session.SourceHash is not { Length: 64 } source ||
                    !source.All(Uri.IsHexDigit))
                    throw new InvalidDataException("文档读取内容已变化。");
                if (expectedSourceHash is not null && (!string.Equals(source, expectedSourceHash, StringComparison.OrdinalIgnoreCase) ||
                    session.Provider != expectedProvider)) throw new SnapshotSourceChangedException();
                if (expectedLayoutHash is not null && !string.Equals(layoutHash, expectedLayoutHash, StringComparison.OrdinalIgnoreCase))
                    throw new SnapshotLayoutChangedException();
                var reason = session.Reason;
                if (reason is { Length: > 1024 } || reason is not null && !PreviewLayoutContract.WellFormed(reason))
                    reason = "仅显示已读取的内容。";
                identity = new(record.OwnerId, record.JobId, record.ItemId, record.Sequence, record.Path, record.Size, record.Modified,
                    source, session.Provider, layoutHash, record.RuleId, session.Coverage, layout.IntrinsicHash, reason);
                segments = new DocumentSnapshotSlot.Segment[ranges.Length];
                long labels = 0;
                for (var index = 0; index < ranges.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var range = ranges[index]; var label = session.DescribeOffset(range.Offset);
                    labels = checked(labels + 128L + 2L * (label?.Length ?? 0));
                    if (labels > DocumentSnapshotSlot.MaximumAccountedBytes) throw new SnapshotCapacityUnavailableException();
                    segments[index] = new(range.Offset, range.Length, label);
                }
                if (!await confirmRecord(identity, token).ConfigureAwait(false)) throw new InvalidDataException("文档记录已变化。");
                token.ThrowIfCancellationRequested();
                text = tee.Finish();
            }
            // The source lease and parser session have been closed before publication. Every later
            // page still requires a fresh source/record verification through the slot callback.
            token.ThrowIfCancellationRequested();
            var ticket = slot.Publish(permit, identity, text, segments, alternatives, token);
            return new(result, identity, ticket);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        { callerToken.ThrowIfCancellationRequested(); throw; }
        catch (OperationCanceledException error) when (!callerToken.IsCancellationRequested && permit.Token.IsCancellationRequested &&
            error.CancellationToken == permit.Token)
        { throw new SnapshotRetiredException(); }
    }
}
