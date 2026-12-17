using Search.Contracts;

namespace Search.Application;

internal sealed class SnapshotRetiredException : OperationCanceledException
{
    internal SnapshotRetiredException() : base("文档预览已失效。") { }
}

// Standalone draft: the host must provide a verified owner, a shared process budget and source verification.
internal sealed class DocumentSnapshotSlot : IDisposable
{
    internal const int MaximumCharacters = 1_010_000;
    internal const int MaximumRanges = 10_000;
    internal const long MaximumAccountedBytes = 32L * 1024 * 1024;
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(5);
    private readonly object gate = new();
    private readonly Timer timer;
    private readonly SemaphoreSlim admission = new(1, 1);
    private readonly CancellationTokenSource closing = new();
    private readonly Guid owner;
    private readonly DocumentSnapshotBudget budget;
    private Entry? current;
    private CapturePermit? active;
    private long generation;
    private bool disposed;

    internal DocumentSnapshotSlot(Guid authenticatedOwner, DocumentSnapshotBudget sharedBudget)
    {
        if (authenticatedOwner == Guid.Empty) throw new ArgumentException("预览所有者无效。");
        owner = authenticatedOwner;
        budget = sharedBudget ?? throw new ArgumentNullException(nameof(sharedBudget));
        timer = new(_ => Expire(DateTimeOffset.UtcNow), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }
    internal sealed record Identity(Guid OwnerId, string JobId, string ItemId, long Sequence, string Path,
        long Size, DateTimeOffset Modified, string SourceHash, string Provider, string LayoutHash,
        string? RuleId, ReadCoverage Coverage, string? IntrinsicHash = null, string? Reason = null);
    internal sealed record Segment(long Offset, int Length, string? Label);
    internal sealed record Page(string Text, long Offset, bool HasMore, ReadCoverage Coverage,
        string SourceHash, string Provider, string LayoutHash);
    internal enum ReadStatus { Ready, Missing, SourceChanged }
    internal sealed record ReadResult(ReadStatus Status, Page? Page = null);
    internal sealed record BorrowResult(ReadStatus Status, ContentReadSession? Session = null);

    private sealed class Entry(Identity identity, string text, Segment[] segments, ContentAlternativeGroup[] alternatives, long bytes, Guid ticket,
        DateTimeOffset lastUsed, DocumentSnapshotBudget.Reservation reservation)
    {
        internal readonly Identity Identity = identity;
        internal readonly string Text = text;
        internal readonly Segment[] Segments = segments;
        internal readonly IReadOnlyList<ContentRange> Ranges = Array.AsReadOnly(segments.Select(s => new ContentRange(s.Offset, s.Length)).ToArray());
        internal readonly IReadOnlyList<ContentAlternativeGroup> Alternatives = Array.AsReadOnly(alternatives);
        internal readonly long Bytes = bytes;
        internal readonly Guid Ticket = ticket;
        internal readonly DocumentSnapshotBudget.Reservation Reservation = reservation;
        internal readonly CancellationTokenSource Invalidated = new();
        // Retirement and every direct session access share this gate. Reset waits for
        // an already-started read to leave the copy boundary before returning.
        internal readonly object AccessGate = new();
        internal DateTimeOffset LastUsed = lastUsed;
        internal int Readers;
        internal bool Retired;
    }

    internal sealed class CapturePermit : IDisposable
    {
        private readonly object cancelGate = new();
        private DocumentSnapshotSlot? slot;
        private DocumentSnapshotBudget.Reservation? reservation;
        private readonly CancellationTokenSource cancellation;
        private Task? cancellationTask;
        private bool closed;
        internal long Generation { get; }
        internal bool Published { get; set; }
        internal CancellationToken Token => cancellation.Token;
        internal CapturePermit(DocumentSnapshotSlot slot, long generation, DocumentSnapshotBudget.Reservation reservation, CancellationToken token)
        { this.slot = slot; Generation = generation; this.reservation = reservation; cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, CancellationToken.None); }
        internal bool BelongsTo(DocumentSnapshotSlot expected) => ReferenceEquals(Volatile.Read(ref slot), expected);
        internal DocumentSnapshotBudget.Reservation TransferReservation()
        {
            lock (cancelGate)
            {
                if (closed || slot is null) throw new OperationCanceledException("文档预览已失效。");
                return Interlocked.Exchange(ref reservation, null) ?? throw new InvalidOperationException("文档预览预算已释放。");
            }
        }
        internal void Cancel()
        {
            lock (cancelGate)
            {
                if (closed) return;
                cancellationTask ??= cancellation.CancelAsync();
                _ = cancellationTask.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        public void Dispose()
        {
            DocumentSnapshotSlot? previous; Task? pending; DocumentSnapshotBudget.Reservation? held;
            lock (cancelGate)
            {
                if (closed) return;
                closed = true; previous = Interlocked.Exchange(ref slot, null); pending = cancellationTask;
                held = Interlocked.Exchange(ref reservation, null);
            }
            if (previous is null) return;
            previous.FinishCapture(this);
            held?.Dispose();
            if (pending is null || pending.IsCompleted) { if (pending?.IsFaulted == true) _ = pending.Exception; cancellation.Dispose(); }
            else _ = pending.ContinueWith(t => { _ = t.Exception; cancellation.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    // A reservation is held before opening a reader and until publication is retired AND all
    // borrowed sessions are disposed. Budget exhaustion returns null without evicting other owners.
    internal async Task<CapturePermit?> AcquireAsync(Guid authenticatedOwner, CancellationToken token)
    {
        if (authenticatedOwner != owner) throw new UnauthorizedAccessException("预览所有者不匹配。");
        long before;
        lock (gate) { ThrowIfDisposed(); before = generation; }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closing.Token);
        try { await admission.WaitAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { token.ThrowIfCancellationRequested(); throw; }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && closing.IsCancellationRequested && error.CancellationToken == linked.Token)
        { throw new SnapshotRetiredException(); }
        try
        {
            lock (gate)
            {
                ThrowIfDisposed(); token.ThrowIfCancellationRequested();
                if (generation != before) throw new SnapshotRetiredException();
                RetireCurrent();
                checked { generation++; }
                var reservation = budget.TryReserve(MaximumAccountedBytes);
                if (reservation is null) { admission.Release(); return null; }
                try { return active = new CapturePermit(this, generation, reservation, token); }
                catch { reservation.Dispose(); throw; }
            }
        }
        catch { admission.Release(); throw; }
    }

    internal Guid Publish(CapturePermit permit, Identity identity, string text, IReadOnlyList<Segment> segments,
        IReadOnlyList<ContentAlternativeGroup> alternatives, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(permit); ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(text); ArgumentNullException.ThrowIfNull(segments); ArgumentNullException.ThrowIfNull(alternatives);
        token.ThrowIfCancellationRequested(); permit.Token.ThrowIfCancellationRequested(); ValidateIdentity(identity);
        if (identity.OwnerId != owner) throw new UnauthorizedAccessException("预览所有者不匹配。");
        if (text.Length > MaximumCharacters || segments.Count > MaximumRanges) throw new SnapshotCapacityUnavailableException();
        var immutable = new Segment[segments.Count];
        // Conservatively count tee buffer + final body, duplicated labels/ranges, and identity.
        long bytes = checked(4L * text.Length + 1024L + 2L * (identity.JobId.Length + identity.ItemId.Length + identity.Path.Length +
            identity.SourceHash.Length + identity.Provider.Length + identity.LayoutHash.Length + (identity.RuleId?.Length ?? 0) +
            (identity.IntrinsicHash?.Length ?? 0) + (identity.Reason?.Length ?? 0)));
        long next = 0;
        for (var i = 0; i < segments.Count; i++)
        {
            token.ThrowIfCancellationRequested(); permit.Token.ThrowIfCancellationRequested();
            var part = segments[i] ?? throw new InvalidDataException("文档位置无法确认。");
            if (part.Offset != next || part.Length < 0 || part.Offset > text.Length || part.Length > text.Length - part.Offset ||
                part.Offset + part.Length >= text.Length || text[checked((int)(part.Offset + part.Length))] != '\n')
                throw new InvalidDataException("文档位置无法确认。");
            next = checked(part.Offset + part.Length + 1);
            bytes = checked(bytes + 192L + 4L * (part.Label?.Length ?? 0));
            if (bytes > MaximumAccountedBytes) throw new SnapshotCapacityUnavailableException();
            immutable[i] = part;
        }
        if (next != text.Length) throw new InvalidDataException("文档位置无法确认。");
        var ranges = immutable.Select(part => new ContentRange(part.Offset, part.Length)).ToArray();
        var frozenAlternatives = ContentAlternativeGroup.Freeze(alternatives, ranges, token);
        if (!alternatives.SequenceEqual(frozenAlternatives)) throw new InvalidDataException("文档内容关联已变化。");
        bytes = checked(bytes + 128L * frozenAlternatives.Length);
        if (bytes > MaximumAccountedBytes) throw new SnapshotCapacityUnavailableException();
        lock (gate)
        {
            ThrowIfDisposed(); token.ThrowIfCancellationRequested(); permit.Token.ThrowIfCancellationRequested();
            if (!permit.BelongsTo(this) || !ReferenceEquals(active, permit) || permit.Generation != generation || permit.Published || current is not null)
                throw new OperationCanceledException("文档选择已变化。", token);
            var ticket = Guid.NewGuid();
            var reservation = permit.TransferReservation();
            try { current = new(identity, text, immutable, frozenAlternatives, bytes, ticket, DateTimeOffset.UtcNow, reservation); }
            catch { reservation.Dispose(); throw; }
            permit.Published = true;
            return ticket;
        }
    }

    internal async Task<BorrowResult> BorrowAsync(Guid authenticatedOwner, Guid ticket, Identity identity,
        Func<Identity, CancellationToken, Task<bool>> verifySource, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(identity); ArgumentNullException.ThrowIfNull(verifySource);
        token.ThrowIfCancellationRequested(); long observed; Entry entry;
        lock (gate)
        {
            ThrowIfDisposed();
            if (authenticatedOwner != owner || identity.OwnerId != owner || current is null || current.Ticket != ticket || current.Identity != identity)
                return new(ReadStatus.Missing);
            observed = generation; entry = current; entry.Readers = checked(entry.Readers + 1);
        }
        var held = true;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, entry.Invalidated.Token);
            bool unchanged;
            try { unchanged = await verifySource(identity, linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested &&
                entry.Invalidated.IsCancellationRequested && error.CancellationToken == linked.Token)
            { return new(ReadStatus.Missing); }
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (disposed || generation != observed || current is null || current.Ticket != ticket || current.Identity != identity)
                    return new(ReadStatus.Missing);
                if (!unchanged) { RetireCurrent(); checked { generation++; } return new(ReadStatus.SourceChanged); }
                entry.LastUsed = DateTimeOffset.UtcNow;
                var session = new SnapshotSession(this, entry);
                held = false; // Session owns this reference until disposal.
                return new(ReadStatus.Ready, session);
            }
        }
        finally { if (held) ReleaseEntry(entry); }
    }
    internal async Task<ReadResult> ReadAsync(Guid authenticatedOwner, Guid ticket, Identity identity, long offset, int characters,
        Func<Identity, CancellationToken, Task<bool>> verifySource, CancellationToken token)
        => await ReadCoreAsync(authenticatedOwner, ticket, identity, offset, characters, false, verifySource, token).ConfigureAwait(false);

    // Find context may begin inside a surrogate pair; align it backward exactly as
    // VerifiedLayoutExcerpt does. Ordinary continuation remains strict.
    internal async Task<ReadResult> ReadFindContextAsync(Guid authenticatedOwner, Guid ticket, Identity identity, long offset, int characters,
        Func<Identity, CancellationToken, Task<bool>> verifySource, CancellationToken token)
        => await ReadCoreAsync(authenticatedOwner, ticket, identity, offset, characters, true, verifySource, token).ConfigureAwait(false);

    private async Task<ReadResult> ReadCoreAsync(Guid authenticatedOwner, Guid ticket, Identity identity, long offset, int characters, bool findContext,
        Func<Identity, CancellationToken, Task<bool>> verifySource, CancellationToken token)
    {
        if (offset < 0 || characters is < 2 or > 65536 || offset > long.MaxValue - characters) throw new ArgumentException("预览位置无效。");
        var result = await BorrowAsync(authenticatedOwner, ticket, identity, verifySource, token).ConfigureAwait(false);
        if (result.Session is null) return new(result.Status);
        await using var session = result.Session;
        try
        {
            var reader = (SnapshotReader)session.Reader;
            var text = reader.Page(offset, characters, findContext, token, out var actualOffset, out var hasMore);
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (disposed || current is null || current.Ticket != ticket || current.Identity != identity) return new(ReadStatus.Missing);
                return new(ReadStatus.Ready, new(text, actualOffset, hasMore, identity.Coverage, identity.SourceHash, identity.Provider, identity.LayoutHash));
            }
        }
        catch (SnapshotRetiredException) { token.ThrowIfCancellationRequested(); return new(ReadStatus.Missing); }
    }
    // Execute the existing matcher while holding a lease, then recheck generation before publishing a result.
    internal async Task<UseResult<T>> UseAsync<T>(Guid authenticatedOwner, Guid ticket, Identity identity,
        Func<Identity, CancellationToken, Task<bool>> verifySource,
        Func<ContentReadSession, CancellationToken, Task<T>> operation, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var result = await BorrowAsync(authenticatedOwner, ticket, identity, verifySource, token).ConfigureAwait(false);
        if (result.Session is null) return new(result.Status, default);
        await using var session = result.Session;
        try
        {
            // Reset must reach post-borrow work too; a cooperative operation observes the
            // linked token, while an uncooperative operation retains its lease and budget.
            var invalidated = ((SnapshotSession)session).InvalidationToken;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, invalidated);
            try
            {
                var value = await operation(session, linked.Token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                linked.Token.ThrowIfCancellationRequested();
                lock (gate)
                {
                    if (disposed || current is null || current.Ticket != ticket || current.Identity != identity) return new(ReadStatus.Missing, default);
                    return new(ReadStatus.Ready, value);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            { token.ThrowIfCancellationRequested(); throw; }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested && invalidated.IsCancellationRequested && error.CancellationToken == linked.Token)
            { return new(ReadStatus.Missing, default); }
        }
        catch (SnapshotRetiredException) { token.ThrowIfCancellationRequested(); return new(ReadStatus.Missing, default); }
    }
    internal sealed record UseResult<T>(ReadStatus Status, T? Value);
    // Fast rejection only; BorrowAsync still performs the authoritative check under its gate.
    internal bool HasCurrent(Guid authenticatedOwner, Guid ticket, Identity identity)
    {
        lock (gate)
            return !disposed && authenticatedOwner == owner && identity.OwnerId == owner && current is not null &&
                current.Ticket == ticket && current.Identity == identity;
    }
    // A late failure from an older capture must never retire a newer selection.
    internal void Abandon(Guid authenticatedOwner, Guid ticket, Identity identity)
    {
        if (authenticatedOwner != owner) throw new UnauthorizedAccessException("预览所有者不匹配。");
        lock (gate)
        {
            if (!disposed && current is not null && current.Ticket == ticket && current.Identity == identity)
            { RetireCurrent(); checked { generation++; } }
        }
    }
    internal void Reset(Guid authenticatedOwner)
    {
        if (authenticatedOwner != owner) throw new UnauthorizedAccessException("预览所有者不匹配。");
        CapturePermit? pending;
        lock (gate) { ThrowIfDisposed(); RetireCurrent(); checked { generation++; } pending = active; }
        pending?.Cancel();
    }
    internal void Expire(DateTimeOffset now)
    {
        lock (gate) { if (!disposed && current is not null && current.Readers == 0 && now - current.LastUsed >= Idle) { RetireCurrent(); checked { generation++; } } }
    }
    private void RetireCurrent()
    {
        var old = current; current = null;
        if (old is null) return;
        lock (old.AccessGate) Volatile.Write(ref old.Retired, true);
        var cancelled = old.Invalidated.CancelAsync();
        _ = cancelled.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        if (old.Readers == 0) old.Reservation.Dispose();
    }
    private void ReleaseEntry(Entry entry)
    {
        lock (gate)
        {
            if (entry.Readers <= 0) throw new InvalidOperationException("文档预览引用无效。");
            entry.Readers--;
            if (entry.Readers == 0 && entry.Retired) entry.Reservation.Dispose();
            else if (entry.Readers == 0 && ReferenceEquals(current, entry)) entry.LastUsed = DateTimeOffset.UtcNow;
        }
    }
    private void FinishCapture(CapturePermit permit)
    {
        lock (gate) { if (ReferenceEquals(active, permit)) active = null; }
        admission.Release();
    }
    private static void ValidateIdentity(Identity identity)
    {
        if (identity.OwnerId == Guid.Empty || string.IsNullOrWhiteSpace(identity.JobId) || identity.JobId.Length > 256 ||
            string.IsNullOrWhiteSpace(identity.ItemId) || identity.ItemId.Length > 256 || identity.Sequence <= 0 ||
            string.IsNullOrWhiteSpace(identity.Path) || identity.Path.Length > 32767 || identity.Size < 0 ||
            identity.Provider != "document:segments-v1" || identity.Coverage != ReadCoverage.Partial ||
            !ValidHash(identity.SourceHash) || !ValidHash(identity.LayoutHash) ||
            identity.IntrinsicHash is { } intrinsic && !ValidHash(intrinsic) || identity.RuleId is { Length: > 128 } || identity.Reason is { Length: > 1024 })
            throw new ArgumentException("文档预览身份无效。");
    }
    private static bool ValidHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private void ThrowIfDisposed() { if (disposed) throw new ObjectDisposedException(nameof(DocumentSnapshotSlot)); }
    public void Dispose()
    {
        CapturePermit? pending;
        lock (gate) { if (disposed) return; disposed = true; RetireCurrent(); checked { generation++; } pending = active; }
        pending?.Cancel();
        var stopped = closing.CancelAsync();
        _ = stopped.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        timer.Dispose();
    }

    private sealed class SnapshotSession : ContentReadSession
    {
        private readonly DocumentSnapshotSlot slot;
        private readonly object sessionGate = new();
        private Entry? entry;
        private readonly SnapshotReader reader;
        private readonly RangeView ranges;
        private readonly AlternativeView alternatives;
        internal SnapshotSession(DocumentSnapshotSlot slot, Entry entry) { this.slot = slot; this.entry = entry; reader = new SnapshotReader(entry); ranges = new RangeView(this); alternatives = new AlternativeView(this); }
        private T Access<T>(Func<Entry, T> action)
        {
            lock (sessionGate)
            {
                var value = entry ?? throw new SnapshotRetiredException();
                lock (value.AccessGate)
                {
                    if (value.Retired) throw new SnapshotRetiredException();
                    return action(value);
                }
            }
        }
        public override TextReader Reader => Access(_ => reader);
        internal CancellationToken InvalidationToken => Access(value => value.Invalidated.Token);
        public override string Provider => Access(value => value.Identity.Provider);
        public override ReadCoverage Coverage => Access(value => value.Identity.Coverage);
        public override PreviewContentStatus? ContentStatus => Access(_ => PreviewContentStatus.Available);
        public override string? Reason => Access(value => value.Identity.Reason);
        public override string? SourceHash => Access(value => value.Identity.SourceHash);
        public override IReadOnlyList<ContentRange> MatchRanges => Access(_ => ranges);
        public override IReadOnlyList<ContentAlternativeGroup> AlternativeGroups => Access(_ => alternatives);
        public override string? DescribeOffset(long offset) => Access(value =>
            {
                var parts = value.Segments; int low = 0, high = parts.Length - 1;
                while (low <= high)
                {
                    var middle = low + (high - low) / 2; var part = parts[middle];
                    if (offset < part.Offset) high = middle - 1;
                    else if (offset > part.Offset + part.Length) low = middle + 1;
                    else return part.Label ?? base.DescribeOffset(offset);
                }
                return base.DescribeOffset(offset);
            });
        public override ValueTask DisposeAsync()
        {
            Entry? old;
            lock (sessionGate) { old = entry; if (old is null) return ValueTask.CompletedTask; reader.Dispose(); entry = null; }
            if (old is not null) slot.ReleaseEntry(old);
            return ValueTask.CompletedTask;
        }
        private int RangeCount => Access(value => value.Ranges.Count);
        private ContentRange RangeAt(int index) => Access(value => value.Ranges[index]);
        private int AlternativeCount => Access(value => value.Alternatives.Count);
        private ContentAlternativeGroup AlternativeAt(int index) => Access(value => value.Alternatives[index]);
        private sealed class AlternativeView(SnapshotSession session) : IReadOnlyList<ContentAlternativeGroup>
        {
            public int Count => session.AlternativeCount;
            public ContentAlternativeGroup this[int index] => session.AlternativeAt(index);
            public IEnumerator<ContentAlternativeGroup> GetEnumerator() { for (var i = 0; i < Count; i++) yield return this[i]; }
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }
        private sealed class RangeView(SnapshotSession session) : IReadOnlyList<ContentRange>
        {
            public int Count => session.RangeCount;
            public ContentRange this[int index] => session.RangeAt(index);
            public IEnumerator<ContentRange> GetEnumerator() { for (var i = 0; i < Count; i++) yield return this[i]; }
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
    private sealed class SnapshotReader : TextReader
    {
        private readonly object readGate = new();
        private Entry? entry;
        private StringReader? reader;
        internal SnapshotReader(Entry entry) { this.entry = entry; reader = new StringReader(entry.Text); }
        private Entry Value => entry is { } value && !Volatile.Read(ref value.Retired) ? value : throw new SnapshotRetiredException();
        // The integration contract uses cancellation-aware async reads. Do not let TextReader's
        // default synchronous implementations silently report EOF to an unsupported caller.
        public override int Peek() => throw new NotSupportedException("仅支持异步读取。");
        public override int Read() => throw new NotSupportedException("仅支持异步读取。");
        public override int Read(char[] buffer, int index, int count) => throw new NotSupportedException("仅支持异步读取。");
        public override int Read(Span<char> buffer) => throw new NotSupportedException("仅支持异步读取。");
        public override string ReadToEnd() => throw new NotSupportedException("仅支持异步读取。");
        public override string? ReadLine() => throw new NotSupportedException("仅支持异步读取。");
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            lock (readGate)
            {
                cancellationToken.ThrowIfCancellationRequested(); var value = Value;
                lock (value.AccessGate)
                {
                    if (value.Retired) throw new SnapshotRetiredException();
                    return ValueTask.FromResult(reader!.Read(buffer.Span));
                }
            }
        }
        public override Task<int> ReadAsync(char[] buffer, int index, int count) => ReadAsync(buffer.AsMemory(index, count)).AsTask();
        internal string Page(long offset, int characters, bool findContext, CancellationToken token, out long actualOffset, out bool hasMore)
        {
            lock (readGate)
            {
                token.ThrowIfCancellationRequested(); var entry = Value;
                lock (entry.AccessGate)
                {
                if (entry.Retired) throw new SnapshotRetiredException();
                if (offset > entry.Text.Length) throw new ArgumentException("预览位置无效。");
                var start = checked((int)offset);
                if (start < entry.Text.Length && char.IsLowSurrogate(entry.Text[start]))
                {
                    if (!findContext || start == 0 || !char.IsHighSurrogate(entry.Text[start - 1])) throw new ArgumentException("预览位置位于字符内部。");
                    start--;
                }
                actualOffset = start;
                var length = Math.Min(characters, entry.Text.Length - start);
                if (length > 0 && char.IsHighSurrogate(entry.Text[start + length - 1]))
                {
                    if (start + length >= entry.Text.Length || !char.IsLowSurrogate(entry.Text[start + length])) throw new InvalidDataException("预览内容包含无法显示的字符。");
                    length--;
                }
                var text = entry.Text.Substring(start, length);
                if (!PreviewLayoutContract.WellFormed(text)) throw new InvalidDataException("预览内容包含无法显示的字符。");
                token.ThrowIfCancellationRequested(); hasMore = start + length < entry.Text.Length; return text;
                }
            }
        }
        protected override void Dispose(bool disposing) { lock (readGate) { if (disposing) { reader?.Dispose(); reader = null; entry = null; } } base.Dispose(disposing); }
    }
}
