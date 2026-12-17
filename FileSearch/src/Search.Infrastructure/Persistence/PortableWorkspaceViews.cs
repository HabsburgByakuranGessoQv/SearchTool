using Search.Contracts;

namespace Search.Infrastructure.Persistence;

// Bounded leases over detached, validated packages. Original task IDs are only
// meaningful inside this registry and are never passed to the live task store.
public sealed class PortableWorkspaceViews(PortableWorkspaceFileStore files, TimeProvider? time = null) : IDisposable
{
    private sealed class Entry(PortableViewOpen request, DateTimeOffset touched)
    {
        internal readonly string Id = request.ViewId;
        internal readonly PortableViewOpen Request = request;
        internal readonly CancellationTokenSource Closing = new();
        internal DateTimeOffset Touched = touched;
        internal int Readers = 1; // The opening operation owns the first lease.
        internal bool Retired;
        internal PortableWorkspaceStaging? Stage;
        internal PortableWorkspaceView? View;
    }

    internal Action<CancellationToken>? BeforeRead { get; set; }
    private readonly object gate = new();
    private readonly SemaphoreSlim capacity = new(PortableViewContract.MaximumViews);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> closed = new(StringComparer.Ordinal);
    private bool disposed;
    private DateTimeOffset Now => (time ?? TimeProvider.System).GetUtcNow();

    public async Task<PortableWorkspaceView> OpenAsync(PortableViewOpen request, CancellationToken token = default,
        Action<long>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        PortableWorkspaceProtocol.SavedId(request.ViewId);
        PortableWorkspaceProtocol.Validate(request.Selection);
        token.ThrowIfCancellationRequested();
        Prune();
        Entry entry;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (closed.ContainsKey(request.ViewId)) throw new InvalidOperationException("这个会话视图已关闭，请重新打开。");
            if (entries.TryGetValue(request.ViewId, out var existing))
            {
                if (existing.Request != request) throw new InvalidDataException("只读视图与保存文件不一致。");
                if (existing.View is null) throw new IOException("会话仍在打开，请稍候确认。");
                existing.Touched = Now;
                return Copy(existing.View);
            }
            if (!capacity.Wait(0)) throw new IOException("最多同时打开四个保存包，请先关闭一个。");
            entry = new(request, Now);
            entries.Add(entry.Id, entry);
        }
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, entry.Closing.Token);
            var stage = await files.OpenAsync(request.Selection.Id, request.Selection.Stamp, cancellation.Token, progress).ConfigureAwait(false);
            // Ownership transfers before any later validation or cancellation.
            lock (gate) entry.Stage = stage;
            var (sessions, captions) = stage.DescribeSessions(request.IncludeSearchCaptions, cancellation.Token);
            var receipt = new PortableWorkspaceImportReceipt(request.Selection.Id, stage.Receipt, sessions);
            var result = new PortableWorkspaceView(entry.Id, receipt, PortableViewContract.IdleSeconds) { SearchCaptions = captions };
            PortableViewContract.Validate(result, request.Selection.Id);
            lock (gate)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (disposed || entry.Retired) throw new OperationCanceledException(cancellation.Token);
                entry.View = result;
                entry.Touched = Now;
            }
            return Copy(result);
        }
        catch (Exception error)
        {
            lock (gate)
            {
                if (entries.TryGetValue(entry.Id, out var current) && ReferenceEquals(current, entry)) entries.Remove(entry.Id);
                entry.Retired = true;
                RememberClosed(entry.Id);
            }
            try { entry.Closing.Cancel(); }
            catch (Exception cleanup) { error.Data["PortableView.Cancel"] = cleanup; }
            throw;
        }
        finally { Release(entry); }
    }

    public PortableWorkspaceSession ReadSession(PortableViewSession request, CancellationToken token = default)
    {
        PortableViewContract.Validate(request);
        using var lease = Acquire(request.ViewId, token);
        return lease.Stage.ReadSession(request.JobId, lease.Token);
    }

    public PortableViewPage ReadPage(PortableViewPageRequest request, CancellationToken token = default)
    {
        PortableViewContract.Validate(request);
        using var lease = Acquire(request.ViewId, token);
        BeforeRead?.Invoke(lease.Token);
        return lease.Stage.ReadViewPage(request, lease.Token);
    }

    public PortableViewSelection ReadSelection(PortableViewSelection request, CancellationToken token = default)
    {
        var copy = PortableViewSelectionContract.Copy(request);
        using var lease = Acquire(copy.ViewId, token);
        BeforeRead?.Invoke(lease.Token);
        return lease.Stage.ReadViewSelection(copy, lease.Token);
    }

    public PortableOrderedPage ReadOrderedPage(PortableOrderedPageRequest request, CancellationToken token = default)
    {
        PortableViewOrder.Validate(request);
        using var lease = Acquire(request.Page.ViewId, token);
        BeforeRead?.Invoke(lease.Token);
        return lease.Stage.ReadOrderedViewPage(request, lease.Token);
    }

    public bool Close(string viewId)
    {
        PortableWorkspaceProtocol.SavedId(viewId);
        return CloseCore(viewId, null);
    }

    private bool CloseCore(string viewId, DateTimeOffset? expiredBefore)
    {
        Entry? entry;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var known = entries.TryGetValue(viewId, out entry);
            if (expiredBefore is { } before && (!known || entry!.Readers != 0 || entry.Touched >= before)) return false;
            // A close arriving before a delayed open must also retire that ID.
            // Renewed or newly borrowed views are rechecked before expiration.
            if (!RememberClosed(viewId, required: known)) return false;
            if (!entries.Remove(viewId, out entry)) return true;
            entry.Retired = true;
            entry.Readers++; // Keep cancellation callbacks away from disposal.
        }
        try { entry.Closing.Cancel(); }
        finally { Release(entry); }
        return true;
    }

    private Lease Acquire(string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Prune();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!entries.TryGetValue(id, out var entry) || entry.Retired || entry.Stage is null || entry.View is null)
                throw new InvalidOperationException("保存会话视图已关闭或过期，请重新打开。");
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, entry.Closing.Token);
            entry.Readers++;
            entry.Touched = Now;
            return new(this, entry, cancellation);
        }
    }

    private void Prune()
    {
        string[] expired;
        DateTimeOffset before;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            before = Now.AddSeconds(-PortableViewContract.IdleSeconds);
            foreach (var id in closed.Where(pair => pair.Value < before).Select(pair => pair.Key).ToArray()) closed.Remove(id);
            expired = entries.Values.Where(entry => entry.Readers == 0 && entry.Touched < before).Select(entry => entry.Id).ToArray();
        }
        foreach (var id in expired) CloseCore(id, before);
    }

    // Called under gate. Normal closed views fit comfortably; hostile unknown
    // close IDs cannot cause an unbounded retained cancellation catalog.
    private bool RememberClosed(string id, bool required = false)
    {
        var now = Now;
        foreach (var expired in closed.Where(pair => pair.Value < now.AddSeconds(-PortableViewContract.IdleSeconds)).Select(pair => pair.Key).ToArray())
            closed.Remove(expired);
        if (closed.ContainsKey(id)) { closed[id] = now; return true; }
        if (closed.Count >= 512)
        {
            if (!required) return false;
            // A full unknown-ID catalog must never prevent closing an owned view.
            closed.Remove(closed.MinBy(pair => pair.Value).Key);
        }
        closed.Add(id, Now); return true;
    }

    private void Release(Entry entry)
    {
        var dispose = false;
        lock (gate)
        {
            entry.Readers--;
            if (entry.Readers < 0) throw new InvalidOperationException("只读视图引用计数无效。");
            dispose = entry.Retired && entry.Readers == 0;
        }
        if (!dispose) return;
        // A failed close keeps its capacity reservation rather than repeatedly
        // allocating more temporary databases with uncertain cleanup.
        try { entry.Stage?.Dispose(); }
        finally { entry.Closing.Dispose(); }
        capacity.Release();
    }

    private static PortableWorkspaceView Copy(PortableWorkspaceView value) =>
        value with
        {
            Saved = value.Saved with { Sessions = value.Saved.Sessions.ToArray() },
            SearchCaptions = value.SearchCaptions is { } captions ? new(captions, StringComparer.Ordinal) : null
        };

    public void Dispose()
    {
        Entry[] retired;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            retired = entries.Values.ToArray();
            entries.Clear(); closed.Clear();
            foreach (var entry in retired) { entry.Retired = true; entry.Readers++; }
        }
        List<Exception>? errors = null;
        foreach (var entry in retired)
        {
            try { entry.Closing.Cancel(); }
            catch (Exception error) { (errors ??= []).Add(error); }
            finally
            {
                try { Release(entry); }
                catch (Exception error) { (errors ??= []).Add(error); }
            }
        }
        // Existing operations keep their cancellation sources until their last
        // lease returns. No semaphore or source is disposed underneath them.
        if (errors is not null) throw new AggregateException("只读会话暂存未能完全关闭。", errors);
    }

    private sealed class Lease(PortableWorkspaceViews owner, Entry entry, CancellationTokenSource cancellation) : IDisposable
    {
        private bool disposed;
        internal PortableWorkspaceStaging Stage => entry.Stage!;
        internal CancellationToken Token => cancellation.Token;
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            cancellation.Dispose();
            owner.Release(entry);
        }
    }
}
