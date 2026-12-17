using System.Security.Cryptography;
using System.Text.Json;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Discovery;

/// <summary>Host-owned, memory-only authorization lifecycle. Grant must follow explicit current approval.</summary>
internal sealed class ReparseAuthorizationRegistry : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, State> current = new(StringComparer.Ordinal);
    private readonly HashSet<State> retained = [];
    private bool disposed;
    internal int RetainedCount { get { lock (gate) return retained.Count; } }

    // No persistence and no grant inferred from a job, imported package or saved result.
    internal void Grant(string jobId, ScanRequest request, IReadOnlyList<string> explicitlyApprovedRoots)
    {
        ValidateJob(jobId); ArgumentNullException.ThrowIfNull(explicitlyApprovedRoots);
        var selection = request.LinkedScan ?? throw new ArgumentException("缺少冻结链接意图。");
        var preparation = LinkedScanPreparation.Freeze(request, selection);
        var frozen = preparation.CopyRequest(); var intent = preparation.CopySelection();
        if (!intent.ScopeRoots.SequenceEqual(explicitlyApprovedRoots, StringComparer.Ordinal))
            throw new UnauthorizedAccessException("当前明确批准范围必须与冻结任务逐项一致。");
        var digest = Digest(frozen);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (current.ContainsKey(jobId) || retained.Count >= 16) throw new IOException("任务已有批准或旧授权仍在回收，不能覆盖或扩大额度。");
            var state = new State(jobId, digest, intent);
            current.Add(jobId, state); retained.Add(state);
        }
    }

    internal Lease Acquire(string jobId, ScanRequest request)
    {
        ValidateJob(jobId); LinkedScanSelectionContract.ValidateScope(request);
        var digest = Digest(request);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!current.TryGetValue(jobId, out var state) || state.Revoked || state.Digest != digest)
                throw new UnauthorizedAccessException("没有与当前冻结任务一致的明确链接访问批准。");
            state.Cancellation.Token.ThrowIfCancellationRequested();
            state.Borrowers++; return new(this, state);
        }
    }

    internal Lease AcquireForExecution(string jobId, ScanRequest request)
    {
        LinkedScanSelectionContract.RequireAvailable(request);
        return Acquire(jobId, request);
    }

    internal bool Revoke(string jobId)
    {
        ValidateJob(jobId); State state;
        lock (gate)
        {
            if (!current.Remove(jobId, out state!)) return false;
            state.Revoked = true;
        }
        Cancel(state); return true;
    }

    private void Cancel(State state)
    {
        try { state.Cancellation.Cancel(); }
        finally { lock (gate) { state.CancelCompleted = true; Collect(state); } }
    }
    private void Release(State state)
    { lock (gate) { if (state.Borrowers <= 0) throw new InvalidOperationException(); state.Borrowers--; Collect(state); } }
    private void Collect(State state)
    {
        if (!state.Revoked || !state.CancelCompleted || state.Borrowers != 0) return;
        retained.Remove(state); state.Cancellation.Dispose();
    }

    public void Dispose()
    {
        State[] states;
        lock (gate)
        {
            if (disposed) return;
            disposed = true; states = current.Values.ToArray(); current.Clear();
            foreach (var state in states) state.Revoked = true;
        }
        List<Exception>? failures = null;
        foreach (var state in states)
            try { Cancel(state); } catch (Exception error) { (failures ??= []).Add(error); }
        if (failures is not null) throw new AggregateException("部分链接授权撤销回调失败。", failures);
    }

    internal static string Digest(ScanRequest request)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, Protocol.Json);
        if (bytes.Length > 512 * 1024) throw new ArgumentException("授权任务过大。");
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
    private static void ValidateJob(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl)) throw new ArgumentException("任务标识无效。");
    }

    internal sealed class State
    {
        internal readonly string Job, Digest;
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly ReparseTaskScope Scope;
        internal int Borrowers;
        internal bool Revoked, CancelCompleted;
        internal State(string job, string digest, LinkedScanSelection selection)
        {
            Job = job; Digest = digest;
            Scope = new(selection.ScopeRoots, selection.MaximumReadBytes, selection.MaximumReadCalls,
                selection.MaximumSessions, Cancellation.Token);
        }
    }

    internal sealed class Lease : IDisposable
    {
        private ReparseAuthorizationRegistry? owner;
        private readonly State state;
        internal Lease(ReparseAuthorizationRegistry owner, State state) { this.owner = owner; this.state = state; }
        internal ReparseTaskScope Scope
        {
            get
            {
                if (Volatile.Read(ref owner) is null) throw new ObjectDisposedException(nameof(Lease));
                state.Cancellation.Token.ThrowIfCancellationRequested(); return state.Scope;
            }
        }
        // The caller keeps this lease until worker disposal/retention handoff is confirmed.
        public void Dispose() { Interlocked.Exchange(ref owner, null)?.Release(state); }
    }
}
