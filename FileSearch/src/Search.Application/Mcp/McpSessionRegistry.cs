using Search.Contracts;

namespace Search.Application;

// In-process foundation only. Production has no external grant endpoint.
internal sealed class McpSessionRegistry
{
    private readonly object gate = new();
    private readonly Dictionary<string, McpReadBoundary> sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> retiring = new(StringComparer.Ordinal);
    private const int SessionLimit = 32;
    private Task? shutdownDrain;

    internal void Grant(string connectionId, IEnumerable<string> jobs)
    {
        ValidateConnection(connectionId);
        lock (gate)
        {
            if (shutdownDrain is not null) throw new InvalidOperationException("AI 接入正在关闭。");
            if (retiring.ContainsKey(connectionId)) throw new InvalidOperationException("AI 连接正在结束，请稍后重新授权。");
            if (sessions.TryGetValue(connectionId, out var existing))
            {
                existing.Grant(connectionId, jobs);
                return;
            }
            if (sessions.Count >= SessionLimit) throw new InvalidOperationException("AI 连接数量已达上限。");
            var created = new McpReadBoundary(connectionId, jobs);
            sessions.Add(connectionId, created);
        }
    }

    internal void Revoke(string connectionId)
    {
        ValidateConnection(connectionId);
        lock (gate)
            if (sessions.TryGetValue(connectionId, out var session)) session.Revoke();
    }

    internal Task RevokeAndDrain(string connectionId)
    {
        ValidateConnection(connectionId);
        lock (gate)
            return sessions.TryGetValue(connectionId, out var session)
                ? session.RevokeAndDrain() : Task.CompletedTask;
    }

    // Explicit removal is separate from revocation. A slot is reusable only after
    // every admitted output is confirmed, and a fresh scope invalidates old tokens.
    internal Task RetireAndDrain(string connectionId)
    {
        ValidateConnection(connectionId);
        lock (gate)
        {
            if (retiring.TryGetValue(connectionId, out var pending)) return pending.Task;
            if (!sessions.TryGetValue(connectionId, out var session)) return Task.CompletedTask;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            retiring.Add(connectionId, completion);
            var drain = session.RevokeAndDrain();
            if (drain.IsCompletedSuccessfully)
            {
                sessions.Remove(connectionId);
                retiring.Remove(connectionId);
                completion.SetResult();
            }
            else _ = FinishRetirementAsync(connectionId, session, drain, completion);
            return completion.Task;
        }
    }

    private async Task FinishRetirementAsync(string connectionId, McpReadBoundary session, Task drain, TaskCompletionSource completion)
    {
        try
        {
            await drain.ConfigureAwait(false);
            lock (gate)
            {
                if (sessions.TryGetValue(connectionId, out var current) && ReferenceEquals(current, session))
                    sessions.Remove(connectionId);
                retiring.Remove(connectionId);
                completion.SetResult();
            }
        }
        catch (Exception error)
        {
            // Retain the slot and block reauthorization if completion is uncertain.
            completion.TrySetException(error);
        }
    }

    internal McpDeliveryLease BeginDelivery(string connectionId, long revision, Guid scopeId)
    {
        ValidateConnection(connectionId);
        lock (gate)
        {
            if (shutdownDrain is not null) throw new McpAccessDeniedException();
            if (!sessions.TryGetValue(connectionId, out var session)) throw new McpAccessDeniedException();
            return session.BeginDelivery(connectionId, revision, scopeId);
        }
    }

    internal McpSourceWorkLease BeginSourceWork(string connectionId, string jobId, long revision, Guid scopeId)
    {
        ValidateConnection(connectionId);
        lock (gate)
        {
            if (shutdownDrain is not null || !sessions.TryGetValue(connectionId, out var session)) throw new McpAccessDeniedException();
            return session.BeginSourceWork(connectionId, jobId, revision, scopeId);
        }
    }

    // Shutdown closes all admissions before waiting; uncertain outputs remain pending.
    internal Task CloseAndDrain()
    {
        lock (gate)
        {
            if (shutdownDrain is not null) return shutdownDrain;
            shutdownDrain = Task.WhenAll(sessions.Values.Select(session => session.RevokeAndDrain()));
            return shutdownDrain;
        }
    }

    internal McpCapabilities Capabilities(string connectionId)
    {
        ValidateConnection(connectionId);
        lock (gate)
            return sessions.TryGetValue(connectionId, out var session)
                ? session.Capabilities() : new(false, false, "disabled");
    }

    internal Task<McpStatusReply> ReadStatusAsync(McpStatusRequest request,
        Func<string, CancellationToken, Task<JobInfo>> read, CancellationToken token)
    {
        if (request is null) throw new ArgumentException("AI 请求无效。");
        ValidateConnection(request.ConnectionId);
        McpReadBoundary session;
        lock (gate)
            if (!sessions.TryGetValue(request.ConnectionId, out session!)) throw new McpAccessDeniedException();
        return session.ReadStatusAsync(request, read, token);
    }

    internal McpSharedReply ReadShared(McpSharedSearchRequest request)
    {
        if (request is null) throw new ArgumentException("AI 请求无效。");
        ValidateConnection(request.ConnectionId);
        McpReadBoundary session;
        lock (gate)
            if (!sessions.TryGetValue(request.ConnectionId, out session!)) throw new McpAccessDeniedException();
        return session.ReadShared(request);
    }

    internal bool ValidateRevision(McpRevisionRequest request)
    {
        if (request is null || request.Revision < 0 || request.ScopeId == Guid.Empty) throw new ArgumentException("AI 授权版本无效。");
        ValidateConnection(request.ConnectionId);
        lock (gate)
        {
            if (!sessions.TryGetValue(request.ConnectionId, out var session)) throw new McpAccessDeniedException();
            session.ValidateConnection(request.ConnectionId, request.Revision, request.ScopeId);
            return true;
        }
    }

    private static void ValidateConnection(string connectionId)
    {
        if (!McpIdentity.IsValid(connectionId))
            throw new ArgumentException("AI 连接标识无效。");
    }
}
