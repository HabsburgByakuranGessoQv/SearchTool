using System.Security.Cryptography;
using Search.Application;
using Search.Contracts;

namespace Search.CoreHost;

// Runtime session proof only. The caller must bind approval to the actual desktop
// and retire the corresponding McpSessionRegistry entry on disconnect/revocation.
// This class alone is not a production grant endpoint or a same-user sandbox.
internal sealed class McpSessionCredentials : IDisposable
{
    private const int SecretBytes = 32;
    private const int Limit = 32;
    private readonly object gate = new();
    private readonly Dictionary<Guid, Entry> entries = [];
    private readonly McpSessionRegistry registry;
    private readonly TimeProvider clock;
    private bool disposed;
    private bool admissionsEnabled = true;
    private Task? shutdown;

    internal McpSessionCredentials(McpSessionRegistry registry, TimeProvider? clock = null)
    { this.registry = registry ?? throw new ArgumentNullException(nameof(registry)); this.clock = clock ?? TimeProvider.System; }

    private sealed class Entry(string connectionId, string registryKey, byte[] digest, long createdTimestamp)
    {
        internal string ConnectionId { get; } = connectionId;
        internal string RegistryKey { get; } = registryKey;
        internal byte[] Digest { get; } = digest;
        internal long CreatedTimestamp { get; } = createdTimestamp;
        internal bool Approved;
        internal bool Revoked;
        internal bool AllowContent;
        internal IMcpAuthorizationScope? Scope;
        internal bool ScopeReleaseFailed;
        internal Task? Retirement;
        internal TaskCompletionSource<bool> Approval { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Revocation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // The returned secret is transferred to the requesting adapter only; it must
    // never be stored in a connection template, command line, or application log.
    internal (Guid SessionId, byte[] Secret) CreatePending(string connectionId)
    {
        if (!McpIdentity.IsValid(connectionId)) throw new ArgumentException("AI 连接标识无效。", nameof(connectionId));
        var secret = RandomNumberGenerator.GetBytes(SecretBytes);
        byte[]? digest = null;
        try
        {
            digest = SHA256.HashData(secret);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!admissionsEnabled) throw new InvalidOperationException("AI 接入尚未启用。");
                RemoveExpired();
                if (entries.Count >= Limit) throw new InvalidOperationException("AI 连接数量已达上限。");
                if (entries.Values.Any(entry => StringComparer.Ordinal.Equals(entry.ConnectionId, connectionId)))
                    throw new InvalidOperationException("AI 连接仍在使用，请先结束原会话。");
                Guid id;
                do { id = Guid.NewGuid(); }
                while (id == Guid.Empty || entries.ContainsKey(id) || entries.Values.Any(entry => entry.RegistryKey == id.ToString("N")));
                // SessionId crosses the control channel and must not itself be a
                // usable registry key on legacy RPC endpoints. Authentication is
                // still mandatory at every ingress; this is defense in depth.
                string registryKey;
                do { registryKey = Guid.NewGuid().ToString("N"); }
                while (registryKey == id.ToString("N") || entries.Values.Any(entry => entry.RegistryKey == registryKey) ||
                    entries.Keys.Any(session => session.ToString("N") == registryKey));
                entries.Add(id, new Entry(connectionId, registryKey, digest, clock.GetTimestamp()));
                return (id, secret);
            }
        }
        catch
        {
            CryptographicOperations.ZeroMemory(secret);
            if (digest is not null) CryptographicOperations.ZeroMemory(digest);
            throw;
        }
    }

    // Only an independently authenticated desktop confirmation may call this.
    internal void Approve(Guid sessionId, string[] jobs, IMcpAuthorizationScope? scope = null, bool allowContent = false)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        if (jobs.Length > 1000) throw new ArgumentException("AI 授权任务无效。", nameof(jobs));
        var snapshot = (string[])jobs.Clone();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            RemoveExpired();
            if (!entries.TryGetValue(sessionId, out var entry) || entry.Approved || entry.Revoked)
                throw new InvalidOperationException("AI 连接已变化，请重新确认。");
            scope?.Verify();
            registry.Grant(entry.RegistryKey, snapshot);
            entry.Scope = scope;
            entry.AllowContent = allowContent;
            entry.Approved = true;
            entry.Approval.TrySetResult(true);
        }
    }

    // The control channel uses this to wait without polling. Its owner must
    // enforce the pending deadline and retire the session on disconnect.
    internal Task<bool> WaitForApprovalAsync(Guid sessionId)
    {
        lock (gate)
        {
            if (disposed) return Task.FromResult(false);
            RemoveExpired();
            return entries.TryGetValue(sessionId, out var entry) ? entry.Approval.Task : Task.FromResult(false);
        }
    }

    internal Task WaitForRevocationAsync(Guid sessionId)
    {
        lock (gate)
            return disposed || !entries.TryGetValue(sessionId, out var entry) ? Task.CompletedTask : entry.Revocation.Task;
    }

    internal bool ExpirePending(Guid sessionId)
    {
        lock (gate)
        {
            RemoveExpired();
            return !entries.TryGetValue(sessionId, out var entry) || entry.Revoked;
        }
    }

    internal bool IsApproved(Guid sessionId)
    {
        lock (gate)
            return !disposed && entries.TryGetValue(sessionId, out var entry) && entry.Approved && !entry.Revoked;
    }

    internal bool CanReadContent(string registryKey)
    {
        lock (gate)
            return !disposed && entries.Values.Any(entry => StringComparer.Ordinal.Equals(entry.RegistryKey, registryKey) &&
                entry.Approved && !entry.Revoked && entry.AllowContent);
    }

    // Authentication maps the public session proof to an opaque registry key
    // before this method is called. Admission and scope lookup share the same
    // lock order as retirement, so the retained scope cannot be disposed while
    // the admitted source-work lease remains outstanding.
    internal (McpSourceWorkLease Work, IMcpAuthorizationScope Scope) BeginScopedWork(
        string registryKey, string jobId, long revision, Guid scopeId, bool requireContent = false)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var entry = entries.Values.SingleOrDefault(item => StringComparer.Ordinal.Equals(item.RegistryKey, registryKey));
            if (entry is null || !entry.Approved || entry.Revoked || entry.Scope is null || requireContent && !entry.AllowContent)
                throw new McpAccessDeniedException();
            var work = registry.BeginSourceWork(registryKey, jobId, revision, scopeId);
            return (work, entry.Scope);
        }
    }

    // Only the desktop authority may expose this list to a user. Connection
    // labels are untrusted display text, never a verified client identity.
    internal McpPendingSession[] Pending()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            RemoveExpired();
            return entries.Where(pair => !pair.Value.Approved && !pair.Value.Revoked)
                .Select(pair => new McpPendingSession(pair.Key, pair.Value.ConnectionId)).ToArray();
        }
    }

    internal McpConnectionInfo[] Connections()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            RemoveExpired();
            return entries.Select(pair => new McpConnectionInfo(pair.Key, pair.Value.ConnectionId,
                pair.Value.Revoked ? "ending" : pair.Value.Approved ? "active" : "pending")).ToArray();
        }
    }

    internal bool AdmissionsEnabled { get { lock (gate) return !disposed && admissionsEnabled; } }

    internal void EnableAdmissions()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (entries.Values.Any(entry => entry.Revoked)) throw new InvalidOperationException("AI 连接仍在结束，请稍后重试。");
            admissionsEnabled = true;
        }
    }

    internal Task DisableAndDrainAsync()
    {
        lock (gate)
        {
            if (disposed) return shutdown ?? Task.CompletedTask;
            admissionsEnabled = false;
            var ids = entries.Keys.ToArray();
            return Task.WhenAll(ids.Select(RetireAndDrainAsync));
        }
    }

    internal bool Validate(Guid sessionId, string connectionId, ReadOnlySpan<byte> secret)
        => TryResolve(sessionId, connectionId, secret, out _);

    internal bool TryResolve(Guid sessionId, string connectionId, ReadOnlySpan<byte> secret, out string? registryKey)
    {
        registryKey = null;
        if (!McpIdentity.IsValid(connectionId) || secret.Length != SecretBytes) return false;
        var digest = SHA256.HashData(secret);
        try
        {
            lock (gate)
            {
                if (disposed || !entries.TryGetValue(sessionId, out var entry) || !entry.Approved || entry.Revoked ||
                    !StringComparer.Ordinal.Equals(entry.ConnectionId, connectionId)) return false;
                if (!CryptographicOperations.FixedTimeEquals(entry.Digest, digest)) return false;
                entry.Scope?.Verify();
                registryKey = entry.RegistryKey;
                return true;
            }
        }
        finally { CryptographicOperations.ZeroMemory(digest); }
    }

    // The label stays reserved unless the real registry confirms its drain.
    internal Task RetireAndDrainAsync(Guid sessionId)
    {
        lock (gate)
        {
            if (disposed) return shutdown ?? Task.CompletedTask;
            if (!entries.TryGetValue(sessionId, out var entry)) return shutdown ?? Task.CompletedTask;
            if (entry.Retirement is not null) return entry.Retirement;
            entry.Revoked = true;
            entry.Approval.TrySetResult(false);
            entry.Revocation.TrySetResult();
            CryptographicOperations.ZeroMemory(entry.Digest);
            try
            {
                var drain = entry.Approved ? registry.RetireAndDrain(entry.RegistryKey) : Task.CompletedTask;
                return entry.Retirement = FinishRetirementAsync(sessionId, entry, drain);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { return entry.Retirement = Task.FromException(error); }
        }
    }

    private async Task FinishRetirementAsync(Guid sessionId, Entry expected, Task drain)
    {
        await drain.ConfigureAwait(false);
        lock (gate)
        {
            if (entries.TryGetValue(sessionId, out var entry) && ReferenceEquals(entry, expected))
            {
                ReleaseScope(entry);
                entries.Remove(sessionId);
            }
        }
    }

    // Called with the gate held; approved sessions live until explicit retirement.
    private void RemoveExpired()
    {
        var now = clock.GetTimestamp();
        foreach (var pair in entries.Where(pair => !pair.Value.Approved && !pair.Value.Revoked &&
            clock.GetElapsedTime(pair.Value.CreatedTimestamp, now) >= TimeSpan.FromMinutes(5)).ToArray())
        {
            entries.Remove(pair.Key);
            CryptographicOperations.ZeroMemory(pair.Value.Digest);
            pair.Value.Approval.TrySetResult(false);
            pair.Value.Revocation.TrySetResult();
        }
    }

    internal Task CloseAndDrainAsync()
    {
        lock (gate)
        {
            if (shutdown is not null) return shutdown;
            disposed = true;
            admissionsEnabled = false;
            foreach (var entry in entries.Values)
            {
                CryptographicOperations.ZeroMemory(entry.Digest);
                entry.Approval.TrySetResult(false);
                entry.Revocation.TrySetResult();
            }
            try { return shutdown = FinishShutdownAsync(registry.CloseAndDrain()); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { return shutdown = Task.FromException(error); }
        }
    }

    private async Task FinishShutdownAsync(Task drain)
    {
        await drain.ConfigureAwait(false);
        lock (gate)
        {
            List<Exception>? errors = null;
            foreach (var entry in entries.Values)
            {
                try { ReleaseScope(entry); }
                catch (Exception error) when (error is not OutOfMemoryException) { (errors ??= []).Add(error); }
            }
            if (errors is not null) throw new AggregateException("AI 授权范围释放无法确认。", errors);
            entries.Clear();
        }
    }

    // Called with gate held. Never treat a second Dispose as proof that an
    // earlier failed release actually completed.
    private static void ReleaseScope(Entry entry)
    {
        if (entry.ScopeReleaseFailed) throw new IOException("AI 授权范围释放无法确认。");
        if (entry.Scope is null) return;
        try { entry.Scope.Dispose(); entry.Scope = null; }
        catch { entry.ScopeReleaseFailed = true; throw; }
    }

    public void Dispose()
    {
        var drain = CloseAndDrainAsync();
        _ = drain.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
