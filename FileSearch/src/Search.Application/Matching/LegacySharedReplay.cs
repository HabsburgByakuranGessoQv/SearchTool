using System.Security;
using System.Security.Cryptography;
using Search.Engine;

namespace Search.Application;

internal interface ILegacySharedReplayReader
{
    LegacySharedReplay SharedSource { get; }
    bool IsAtStart { get; }
    bool ReachedEnd { get; }
}

// All consumers replay the same authenticated snapshot after the original read is confirmed.
internal sealed class LegacySharedReplay : IDisposable
{
    private readonly LegacyEncryptedSnapshot? snapshot;
    private readonly ILegacyTextReplaySource? replaySource;
    private string? immutable;
    private readonly LegacyTextByteLayout layout;
    private readonly bool allowSnapshot;
    private readonly object lifetime = new();
    private bool disposed;
    internal long CharacterCount { get; }
    internal bool HasIndependentReplay => replaySource is not null;
    internal bool SnapshotBacked => snapshot is not null;

    private LegacySharedReplay(LegacyEncryptedSnapshot snapshot, LegacyTextByteLayout layout, long characterCount)
    { this.snapshot = snapshot; this.layout = layout; this.allowSnapshot = true; CharacterCount = characterCount; }
    private LegacySharedReplay(string immutable, LegacyTextByteLayout layout, bool allowSnapshot)
    { this.immutable = immutable; this.layout = layout; this.allowSnapshot = allowSnapshot; CharacterCount = immutable.Length; }
    private LegacySharedReplay(ILegacyTextReplaySource source, LegacyTextByteLayout layout, long characterCount)
    { replaySource = source; this.layout = layout; CharacterCount = characterCount; }

    internal static LegacySharedReplay FromImmutable(string content, LegacyTextByteLayout layout, bool allowSnapshot = false)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (layout is not (LegacyTextByteLayout.None or LegacyTextByteLayout.Utf8WithMark or LegacyTextByteLayout.Utf16WithMark))
            throw new InvalidDataException("正文来源无法确认。");
        return new(content, layout, allowSnapshot);
    }

    // Ownership transfers only after the tee has sealed and confirmed the source.
    internal static LegacySharedReplay FromConfirmed(LegacyEncryptedSnapshot snapshot, LegacyTextByteLayout layout, long characterCount)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (characterCount < 0 || layout is not (LegacyTextByteLayout.None or LegacyTextByteLayout.Utf8WithMark or LegacyTextByteLayout.Utf16WithMark))
            throw new ArgumentException("正文来源无法确认。");
        return new(snapshot, layout, characterCount);
    }

    internal static LegacySharedReplay FromReplay(ILegacyTextReplaySource source, LegacyTextByteLayout layout, long characterCount)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanReplayLegacyText || characterCount < 0 ||
            layout is not (LegacyTextByteLayout.None or LegacyTextByteLayout.Utf8WithMark or LegacyTextByteLayout.Utf16WithMark))
            throw new ArgumentException("正文来源无法确认。");
        return new(source, layout, characterCount);
    }

    internal static async Task<LegacySharedReplay?> CaptureAsync(TextReader source, Func<bool> sourceComplete,
        CancellationToken token, Func<LegacyEncryptedSnapshot>? openSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(sourceComplete);
        token.ThrowIfCancellationRequested();
        if ((source as IImmutableContentReader)?.ImmutableContent is { } content)
        {
            var layout = (source as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;
            if (layout is not (LegacyTextByteLayout.None or LegacyTextByteLayout.Utf8WithMark or LegacyTextByteLayout.Utf16WithMark))
                throw new InvalidDataException("正文来源无法确认。");
            var immutableBuffer = new char[8192];
            var offset = 0;
            try
            {
                while (true)
                {
                    var read = await source.ReadAsync(immutableBuffer.AsMemory(), token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (read == 0) break;
                    if (read > content.Length - offset || !immutableBuffer.AsSpan(0, read).SequenceEqual(content.AsSpan(offset, read)))
                        throw new IOException("文档内容在读取时发生变化，请重新检查。");
                    offset += read;
                }
                if (offset != content.Length) throw new IOException("文档内容在读取时发生变化，请重新检查。");
                var immutableComplete = sourceComplete();
                token.ThrowIfCancellationRequested();
                return immutableComplete ? FromImmutable(content, layout, (source as IEncryptedSnapshotEligible)?.AllowEncryptedSnapshot == true) : null;
            }
            finally { Array.Clear(immutableBuffer); }
        }
        if (openSnapshot is null && (source as IEncryptedSnapshotEligible)?.AllowEncryptedSnapshot != true) return null;
        var snapshot = (openSnapshot ?? (() => new LegacyEncryptedSnapshot()))()
            ?? throw new IOException("无法创建正文快照。");
        using var tee = new LegacySnapshotTeeReader(source, snapshot);
        var buffer = new char[8192];
        try
        {
            while (await tee.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) != 0) { }
            var complete = sourceComplete();
            token.ThrowIfCancellationRequested();
            var confirmed = await tee.FinishAsync(complete, token).ConfigureAwait(false);
            if (confirmed is null)
            {
                if (tee.CleanupFailed)
                {
                    var failure = new LegacySnapshotCleanupException(tee.CleanupError ?? new IOException("临时正文未能确认关闭。"));
                    if (tee.CaptureError is not null) failure.Data["LegacySnapshotWriteFailure"] = tee.CaptureError;
                    throw failure;
                }
                return null;
            }
            try
            {
                token.ThrowIfCancellationRequested();
                return FromConfirmed(confirmed, tee.LegacyByteLayout, tee.CharactersRead);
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
            tee.Dispose();
            if (tee.CleanupFailed) LegacySnapshotCleanup.MarkFailure(error);
            throw;
        }
        finally { Array.Clear(buffer); }
    }

    // A report can discard the read if a non-replayable source exceeds the memory limit.
    internal static async Task<LegacySharedReplay?> CaptureForReportAsync(TextReader source, Func<bool> sourceComplete,
        CancellationToken token, Func<LegacyEncryptedSnapshot> openSnapshot)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(sourceComplete);
        ArgumentNullException.ThrowIfNull(openSnapshot);
        if ((source as IImmutableContentReader)?.ImmutableContent is not null)
            return await CaptureAsync(source, sourceComplete, token, openSnapshot).ConfigureAwait(false);
        var layout = (source as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;
        if ((source as IEncryptedSnapshotEligible)?.AllowEncryptedSnapshot == true)
        {
            using var counted = new LegacyReplayReader("", source, layout);
            LegacySharedReplay? snapshot;
            var creationFailed = false;
            LegacyEncryptedSnapshot OpenSnapshot()
            {
                try { return openSnapshot(); }
                catch { creationFailed = true; throw; }
            }
            try { snapshot = await CaptureAsync(counted, sourceComplete, token, OpenSnapshot).ConfigureAwait(false); }
            catch (Exception error) when (creationFailed && (IsScratchFailure(error) || error is ArgumentException) && !LegacySnapshotCleanup.HasUnconfirmedCleanup(error) &&
                source is ILegacyTextReplaySource)
            {
                token.ThrowIfCancellationRequested();
                var drain = new char[8192];
                try { while (await counted.ReadAsync(drain.AsMemory(), token).ConfigureAwait(false) != 0) { } }
                finally { Array.Clear(drain); }
                snapshot = null;
            }
            if (snapshot is not null) return snapshot;
            var completeCapture = sourceComplete();
            token.ThrowIfCancellationRequested();
            return completeCapture && source is ILegacyTextReplaySource { CanReplayLegacyText: true } replaySource
                ? FromReplay(replaySource, layout, counted.CharactersRead) : null;
        }
        var captured = await LegacyTextSnapshot.CapturePrefixAsync(source, token).ConfigureAwait(false);
        if (!captured.AtEnd)
        {
            if (source is not ILegacyTextReplaySource replay) return null;
            long count = captured.Text.Length;
            var buffer = new char[8192];
            try
            {
                while (true)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (read == 0) break;
                    count = checked(count + read);
                }
            }
            finally { Array.Clear(buffer); }
            var sourceConfirmed = sourceComplete();
            token.ThrowIfCancellationRequested();
            return sourceConfirmed && replay.CanReplayLegacyText ? FromReplay(replay, layout, count) : null;
        }
        var complete = sourceComplete();
        token.ThrowIfCancellationRequested();
        return complete ? FromImmutable(captured.Text, layout) : null;
    }

    internal TextReader OpenReader()
    {
        lock (lifetime)
        {
            ThrowIfDisposed();
            if (replaySource is not null) throw new InvalidOperationException("来源重读需要异步确认。");
            return new ReplayReader(immutable is { } content ? new StringReader(content) : snapshot!.OpenReader(layout), layout, this, allowSnapshot);
        }
    }

    internal async Task<VerifiedReader> OpenVerifiedReaderAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (replaySource is null) return new(this, OpenReader(), null, null);
        var session = await replaySource.OpenLegacyTextReplayAsync(token).ConfigureAwait(false);
        if (session is null) { token.ThrowIfCancellationRequested(); throw new LegacyTextReplayUnconfirmedException(); }
        try
        {
            token.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            return new(this, new ReplayReader(session.Reader, layout, this, allowSnapshot: false), replaySource, session);
        }
        catch (Exception error)
        {
            try { await session.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
            { error.Data["ReadCleanupFailure"] = true; error.Data["LegacyReplayCleanup"] = cleanup; }
            throw;
        }
    }

    // The caller must obtain the byte origin from the same confirmed source. The
    // returned text is provisional until ConfirmAsync checks the complete replay.
    internal async Task<VerifiedRange> OpenVerifiedRangeAsync(long offset, int length, long? byteOrigin,
        bool hasCrLf, CancellationToken token)
    {
        if (offset < 0 || length < 0 || offset > CharacterCount || length > CharacterCount - offset)
            throw new ArgumentOutOfRangeException(nameof(offset));
        if (byteOrigin is null && (layout != LegacyTextByteLayout.None || hasCrLf) ||
            byteOrigin is not null && (byteOrigin < 0 || layout is not (LegacyTextByteLayout.Utf8WithMark or LegacyTextByteLayout.Utf16WithMark) ||
                layout == LegacyTextByteLayout.Utf16WithMark && byteOrigin.Value % 2 != 0))
            throw new ArgumentException("正文的原始字节位置无法确认。");
        var lease = await OpenVerifiedReaderAsync(token).ConfigureAwait(false);
        try
        {
            var buffer = new char[8192];
            try
            {
                long skipped = 0;
                while (skipped < offset)
                {
                    token.ThrowIfCancellationRequested();
                    var read = await lease.Reader.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, offset - skipped)), token).ConfigureAwait(false);
                    if (read == 0) throw new InvalidDataException("正文重读范围不完整。");
                    skipped += read;
                }
            }
            finally { Array.Clear(buffer); }
            token.ThrowIfCancellationRequested();
            return new VerifiedRange(lease, length, layout, byteOrigin, hasCrLf);
        }
        catch (Exception error)
        {
            try { await lease.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { error.Data["ReadCleanupFailure"] = true; error.Data["LegacyRangeCleanupFailure"] = cleanup; }
            throw;
        }
    }

    internal sealed class VerifiedRange : IAsyncDisposable
    {
        private readonly VerifiedReader lease;
        private readonly SemaphoreSlim gate = new(1, 1);
        private int remaining;
        private bool disposed;
        private bool faulted;
        internal TextReader Reader { get; }

        internal VerifiedRange(VerifiedReader lease, int length, LegacyTextByteLayout layout, long? byteOrigin, bool hasCrLf)
        {
            this.lease = lease; remaining = length;
            Reader = byteOrigin is { } origin ? new ByteRangeReader(this, length, layout, origin, hasCrLf) : new RangeReader(this);
        }

        private async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken token)
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (faulted) throw new InvalidDataException("正文重读范围无法确认。");
                token.ThrowIfCancellationRequested();
                if (buffer.IsEmpty || remaining == 0) return 0;
                int read;
                try
                {
                    var maximum = Math.Min(buffer.Length, remaining);
                    read = await lease.Reader.ReadAsync(buffer[..maximum], token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (read <= 0 || read > maximum) throw new InvalidDataException("正文重读范围不完整或读取结果无效。");
                }
                catch { faulted = true; throw; }
                remaining -= read;
                return read;
            }
            finally { gate.Release(); }
        }

        internal async Task ConfirmAsync(CancellationToken token)
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (faulted) throw new InvalidDataException("正文重读范围无法确认。");
                if (remaining != 0) throw new InvalidDataException("正文重读范围尚未读完。");
                try { await lease.ConfirmAsync(token).ConfigureAwait(false); }
                catch { faulted = true; throw; }
            }
            finally { gate.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (disposed) return;
                disposed = true;
                try { await lease.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { error.Data["ReadCleanupFailure"] = true; throw; }
            }
            finally { gate.Release(); }
        }

        private class RangeReader(VerifiedRange owner) : TextReader
        {
            private bool closed;
            public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken token = default)
            { ObjectDisposedException.ThrowIf(closed, this); return owner.ReadAsync(buffer, token); }
            public override Task<int> ReadAsync(char[] buffer, int index, int count) => ReadAsync(buffer.AsMemory(index, count)).AsTask();
            protected override void Dispose(bool disposing) { if (disposing) closed = true; base.Dispose(disposing); }
        }

        private sealed class ByteRangeReader(VerifiedRange owner, int length, LegacyTextByteLayout layout, long origin, bool hasCrLf)
            : RangeReader(owner), ILegacyTextByteOriginReader
        {
            public LegacyTextByteLayout LegacyByteLayout => layout;
            public long LegacyByteOrigin => origin;
            public long LegacyLineCharacters => length;
            public bool LegacyLineHasCrLf => hasCrLf;
        }
    }

    internal sealed class VerifiedReader(LegacySharedReplay owner, TextReader reader, ILegacyTextReplaySource? source, ContentReadSession? session) : IAsyncDisposable
    {
        private bool confirmed;
        private int disposed, confirmationFailed;
        private readonly object disposalGate = new();
        private readonly SemaphoreSlim confirmationGate = new(1, 1);
        private Task? disposal;
        internal TextReader Reader { get; } = reader;
        internal async Task ConfirmAsync(CancellationToken token)
        {
            await confirmationGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                lock (owner.lifetime)
                {
                    owner.ThrowIfDisposed();
                    ThrowIfClosed();
                    if (confirmed) return;
                }
                if (source is not null)
                {
                    if (Reader is not ILegacySharedReplayReader { ReachedEnd: true })
                    {
                        var buffer = new char[8192];
                        try { while (await Reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) != 0) { } }
                        finally { Array.Clear(buffer); }
                    }
                    token.ThrowIfCancellationRequested();
                    ThrowIfClosed();
                    var valid = session is not null && source.ConfirmLegacyTextReplay(session);
                    token.ThrowIfCancellationRequested();
                    if (!valid) throw new LegacyTextReplayUnconfirmedException();
                }
                lock (owner.lifetime)
                {
                    owner.ThrowIfDisposed();
                    ThrowIfClosed();
                    token.ThrowIfCancellationRequested();
                    confirmed = true;
                }
            }
            catch { Volatile.Write(ref confirmationFailed, 1); throw; }
            finally { confirmationGate.Release(); }
        }
        private void ThrowIfClosed()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0 ||
                Reader is ReplayReader { IsClosing: true }, this);
            if (Volatile.Read(ref confirmationFailed) != 0) throw new InvalidDataException("正文重读结果无法确认。");
            if (Reader is ReplayReader { IsFaulted: true }) throw new InvalidDataException("正文重读结果无法确认。");
        }
        public ValueTask DisposeAsync()
        {
            lock (disposalGate)
            {
                if (disposal is null)
                {
                    Volatile.Write(ref disposed, 1);
                    if (Reader is ReplayReader tracked) tracked.BeginClose();
                    disposal = DisposeCoreAsync();
                }
                return new ValueTask(disposal);
            }
        }

        private async Task DisposeCoreAsync()
        {
            await confirmationGate.WaitAsync().ConfigureAwait(false);
            try
            {
                Exception? failure = null;
                try
                {
                    if (Reader is ReplayReader tracked) await tracked.DisposeAfterReadsAsync().ConfigureAwait(false);
                    else Reader.Dispose();
                }
                catch (Exception error) when (error is not OutOfMemoryException) { failure = error; }
                try { if (session is not null) await session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { failure = failure is null ? error : new AggregateException(failure, error); }
                if (failure is null) return;
                failure.Data["ReadCleanupFailure"] = true;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
            finally { confirmationGate.Release(); }
        }
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            if (disposed) return;
            Volatile.Write(ref disposed, true);
            immutable = null;
            try { snapshot?.Dispose(); }
            catch (Exception error) when (IsScratchFailure(error))
            { if (!LegacySnapshotCleanup.Report()) throw new LegacySnapshotCleanupException(error); }
        }
    }

    private void ThrowIfDisposed()
    { if (Volatile.Read(ref disposed)) throw new ObjectDisposedException(nameof(LegacySharedReplay)); }

    internal string? GetImmutableContent()
    {
        lock (lifetime) { ThrowIfDisposed(); return immutable; }
    }

    private static bool IsScratchFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        SecurityException or CryptographicException;

    private sealed class ReplayReader(TextReader inner, LegacyTextByteLayout layout, LegacySharedReplay shared, bool allowSnapshot)
        : TextReader, ILegacyTextByteLayoutReader, IEncryptedSnapshotEligible, ILegacySharedReplayReader, ILegacyTextReplaySource
    {
        private bool started;
        private bool ended;
        private readonly SemaphoreSlim readGate = new(1, 1);
        private int closing, innerDisposed, faulted;
        internal bool IsClosing => Volatile.Read(ref closing) != 0;
        internal bool IsFaulted => Volatile.Read(ref faulted) != 0;
        public LegacyTextByteLayout LegacyByteLayout => layout;
        public bool AllowEncryptedSnapshot => allowSnapshot;
        public LegacySharedReplay SharedSource => shared;
        public bool IsAtStart => !started;
        public bool ReachedEnd => ended && !IsFaulted;
        public bool CanReplayLegacyText => !Volatile.Read(ref shared.disposed) && shared.replaySource?.CanReplayLegacyText == true;
        public Task<ContentReadSession?> OpenLegacyTextReplayAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            shared.ThrowIfDisposed();
            return shared.replaySource is { } source ? source.OpenLegacyTextReplayAsync(token) : Task.FromResult<ContentReadSession?>(null);
        }
        public bool ConfirmLegacyTextReplay(ContentReadSession replay)
        {
            shared.ThrowIfDisposed();
            return shared.replaySource?.ConfirmLegacyTextReplay(replay) == true;
        }
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken token = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closing) != 0, this);
            await readGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref closing) != 0, this);
                shared.ThrowIfDisposed();
                if (IsFaulted) throw new InvalidDataException("正文重读结果无法确认。");
                if (!buffer.IsEmpty) started = true;
                try
                {
                    var read = await inner.ReadAsync(buffer, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (read < 0 || read > buffer.Length) throw new InvalidDataException("正文读取结果无效。");
                    ObjectDisposedException.ThrowIf(Volatile.Read(ref closing) != 0, this);
                    shared.ThrowIfDisposed();
                    if (!buffer.IsEmpty && read == 0) ended = true;
                    return read;
                }
                catch { Volatile.Write(ref faulted, 1); throw; }
            }
            finally { readGate.Release(); }
        }
        public override Task<int> ReadAsync(char[] buffer, int index, int count) => ReadAsync(buffer.AsMemory(index, count)).AsTask();
        internal void BeginClose() => Volatile.Write(ref closing, 1);
        internal async ValueTask DisposeAfterReadsAsync()
        {
            BeginClose();
            await readGate.WaitAsync().ConfigureAwait(false);
            try { DisposeInner(); base.Dispose(true); }
            finally { readGate.Release(); }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                BeginClose();
                if (!readGate.Wait(0))
                {
                    var error = new IOException("读取仍在进行，无法立即确认关闭。");
                    error.Data["ReadCleanupFailure"] = true;
                    throw error;
                }
                try { DisposeInner(); }
                finally { readGate.Release(); }
            }
            base.Dispose(disposing);
        }
        private void DisposeInner()
        { if (Interlocked.Exchange(ref innerDisposed, 1) == 0) inner.Dispose(); }
    }
}
