using System.Runtime.ExceptionServices;
using Search.Infrastructure.Runtime;

namespace Search.Infrastructure.Reading;

internal interface IDocumentParseCacheStorage
{
    Task<ParsedDocument?> ReadAsync(DocumentParseKey key, CancellationToken token);
    Task<bool> WriteAsync(DocumentParseKey key, ParsedDocument value, CancellationToken token);
    int Clear(CancellationToken token);
    DocumentParseDiskStatus ReadStatus(CancellationToken token);
}

internal sealed record DocumentParseDiskProbe(long Generation, ParsedDocument? Value);
internal sealed record DocumentParsePersistenceState(bool Enabled, bool Available, bool Closing, long Generation,
    DocumentParseDiskStatus? Storage, string? Notice);

// Owns only optional disk-cache operations. Epoch changes cancel old work,
// publication is serialized with clear, and close waits for held file operations.
// No unobserved background writes or automatic retries are started here.
internal sealed class DocumentParseCachePersistence(IDocumentParseCacheStorage storage, bool initiallyEnabled = false)
{
    private readonly IDocumentParseCacheStorage disk = storage ?? throw new ArgumentNullException(nameof(storage));
    private readonly object stateGate = new();
    private readonly SemaphoreSlim operations = new(1);
    private CancellationTokenSource epoch = new();
    private long generation = 1;
    private bool enabled = initiallyEnabled;
    private bool unavailable, closing;
    private Task? closingTask;

    internal bool CanRead { get { lock (stateGate) return enabled && !unavailable && !closing; } }

    internal async Task<DocumentParseDiskProbe> ReadAsync(DocumentParseKey key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lease = Capture(token, requireEnabled: true, out var observed);
        if (lease is null) return new(observed, null);
        var held = false;
        try
        {
            await operations.WaitAsync(lease.Token).ConfigureAwait(false); held = true;
            if (!Current(lease, requireEnabled: true)) return new(lease.Generation, null);
            var value = await disk.ReadAsync(key, lease.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(lease.Generation, Current(lease, requireEnabled: true) ? value : null);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && lease.Token.IsCancellationRequested && error.InnerException is null) { return new(lease.Generation, null); }
        catch (OperationCanceledException error) when (token.IsCancellationRequested) { CheckFailure(error); throw; }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        { MarkUnavailable(error, lease.Generation); return new(lease.Generation, null); }
        finally { if (held) operations.Release(); }
    }

    internal async Task<bool> StoreAsync(DocumentParseKey key, ParsedDocument value, long expectedGeneration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lease = Capture(token, requireEnabled: true, out _);
        if (lease is null || lease.Generation != expectedGeneration) return false;
        var held = false;
        try
        {
            await operations.WaitAsync(lease.Token).ConfigureAwait(false); held = true;
            if (!Current(lease, requireEnabled: true)) return false;
            var written = await disk.WriteAsync(key, value, lease.Token).ConfigureAwait(false);
            // A committed write remains on disk until a following clear removes
            // it. Returning false after an epoch change never rolls it back.
            token.ThrowIfCancellationRequested();
            return written && Current(lease, requireEnabled: true);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && lease.Token.IsCancellationRequested && error.InnerException is null) { return false; }
        catch (OperationCanceledException error) when (token.IsCancellationRequested) { CheckFailure(error); throw; }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        { MarkUnavailable(error, lease.Generation); return false; }
        finally { if (held) operations.Release(); }
    }

    internal async Task ConfigureAsync(bool value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var selected = ChangeEpoch(value, clearFault: true, close: false);
        var held = false;
        try
        {
            await operations.WaitAsync(token).ConfigureAwait(false); held = true;
            lock (stateGate)
                if (closing || generation != selected) throw new InvalidOperationException("持久缓存设置已被更新，请刷新核对。");
        }
        finally { if (held) operations.Release(); }
    }

    internal async Task ClearAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var selected = ChangeEpoch(null, clearFault: false, close: false);
        var held = false;
        try
        {
            await operations.WaitAsync(token).ConfigureAwait(false); held = true;
            lock (stateGate)
                if (closing || generation != selected) throw new InvalidOperationException("持久缓存状态已变化，清空尚未确认。");
            await Task.Run(() => disk.Clear(token), CancellationToken.None).ConfigureAwait(false);
            lock (stateGate)
                if (generation == selected) unavailable = false;
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested) { CheckFailure(error); throw; }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            MarkUnavailable(error, selected);
            throw new IOException("磁盘解析缓存未能全部确认清空，原文件和未确认内容已保留，请刷新核对。", error);
        }
        finally { if (held) operations.Release(); }
    }

    internal async Task<DocumentParsePersistenceState> ReadStateAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lease = Capture(token, requireEnabled: false, out _);
        if (lease is null) return Snapshot(null);
        var held = false;
        try
        {
            await operations.WaitAsync(lease.Token).ConfigureAwait(false); held = true;
            if (!Current(lease, requireEnabled: false)) return Snapshot(null);
            var status = await Task.Run(() => disk.ReadStatus(lease.Token), CancellationToken.None).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return Current(lease, requireEnabled: false) ? Snapshot(status) : Snapshot(null);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && lease.Token.IsCancellationRequested && error.InnerException is null) { return Snapshot(null); }
        catch (OperationCanceledException error) when (token.IsCancellationRequested) { CheckFailure(error); throw; }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        { MarkUnavailable(error, lease.Generation); return Snapshot(null); }
        finally { if (held) operations.Release(); }
    }

    internal Task CloseAsync()
    {
        lock (stateGate)
        {
            if (closingTask is not null) return closingTask;
            var previous = epoch; epoch = new(); generation = checked(generation + 1);
            closing = true; enabled = false;
            // Cancellation callbacks run outside stateGate. The single returned
            // task tracks both cancellation and draining, including failures.
            return closingTask = Task.Run(async () =>
            {
                Exception? failure = null;
                try { previous.Cancel(); }
                catch (Exception error) { failure = error; }
                finally { previous.Dispose(); }
                try { await DrainAsync().ConfigureAwait(false); }
                catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
                if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            });
        }
    }

    private async Task DrainAsync()
    {
        await operations.WaitAsync().ConfigureAwait(false);
        try { lock (stateGate) epoch.Dispose(); }
        finally { operations.Release(); }
    }

    private long ChangeEpoch(bool? value, bool clearFault, bool close)
    {
        CancellationTokenSource previous;
        long selected;
        lock (stateGate)
        {
            if (closing) throw new IOException("持久缓存正在关闭。");
            previous = epoch; epoch = new(); selected = checked(++generation);
            if (value is { } requested) enabled = requested;
            if (clearFault) unavailable = false;
            if (close) { closing = true; enabled = false; }
        }
        try { previous.Cancel(); } finally { previous.Dispose(); }
        return selected;
    }

    private Lease? Capture(CancellationToken caller, bool requireEnabled, out long observed)
    {
        lock (stateGate)
        {
            observed = generation;
            if (closing || requireEnabled && (!enabled || unavailable)) return null;
            return new(generation, CancellationTokenSource.CreateLinkedTokenSource(caller, epoch.Token));
        }
    }
    private bool Current(Lease lease, bool requireEnabled)
    {
        lock (stateGate) return !closing && generation == lease.Generation && !lease.Token.IsCancellationRequested &&
            (!requireEnabled || enabled && !unavailable);
    }
    private DocumentParsePersistenceState Snapshot(DocumentParseDiskStatus? disk)
    {
        lock (stateGate) return new(enabled, !unavailable && !closing, closing, generation, disk,
            closing ? "持久缓存正在关闭。" : unavailable ? "持久缓存本次不可用，直接读取和内存缓存仍可使用。" : null);
    }
    private static void CheckFailure(Exception error)
    {
        var inspected = ReaderFaultPolicy.ScanSessionFault(error);
        if (inspected.Fatal is { } fatal) ExceptionDispatchInfo.Capture(fatal).Throw();
        if (inspected.Incomplete) ExceptionDispatchInfo.Capture(error).Throw();
    }
    private void MarkUnavailable(Exception error, long selected)
    {
        CheckFailure(error);
        lock (stateGate) if (generation == selected) unavailable = true;
    }

    private sealed class Lease(long generation, CancellationTokenSource source) : IDisposable
    {
        internal long Generation { get; } = generation;
        internal CancellationToken Token => source.Token;
        public void Dispose() => source.Dispose();
    }
}

