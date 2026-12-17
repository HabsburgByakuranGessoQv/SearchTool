using System.Text.Json;
using Search.Contracts;

namespace Search.Application;

public sealed class McpAccessDeniedException : Exception
{
    public McpAccessDeniedException() : base("AI 接入尚未启用或当前任务未授权。") { }
}

public sealed class McpReadBoundary
{
    private readonly object gate = new();
    private string? connectionId;
    private readonly HashSet<string> sharedJobs = new(StringComparer.Ordinal);
    private long revision;
    private readonly Guid scopeId = Guid.NewGuid();
    private bool revoked;
    private int deliveries;
    private TaskCompletionSource? deliveriesDrained;
    private readonly HashSet<McpSourceWorkLease> sources = [];
    private TaskCompletionSource? sourcesDrained;
    private Task stopRequests = Task.CompletedTask;

    // A new boundary starts closed; only the authenticated desktop approval path may grant it.
    public McpReadBoundary() { }
    internal McpReadBoundary(string connectionId, IEnumerable<string> sharedJobs)
    { Grant(connectionId, sharedJobs); }

    // In-process only: external requests cannot directly construct a grant.
    internal void Grant(string connection, IEnumerable<string> jobs)
    {
        if (!McpIdentity.IsValid(connection) || jobs is null)
            throw new ArgumentException("AI 授权信息无效。");
        long observed;
        lock (gate) observed = revision;
        var validated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in jobs)
            if (!McpIdentity.IsValid(job) || !validated.Add(job) || validated.Count > 1000)
                throw new ArgumentException("AI 授权任务无效。");
        lock (gate)
        {
            if (revision != observed) throw new InvalidOperationException("AI 授权已发生变化，请重新确认。");
            if (deliveries != 0 || sources.Count != 0 || !stopRequests.IsCompletedSuccessfully)
                throw new InvalidOperationException("AI 操作仍在结束，请稍后重新授权。");
            connectionId = connection;
            sharedJobs.Clear();
            sharedJobs.UnionWith(validated);
            revoked = false;
            stopRequests = Task.CompletedTask;
            revision++;
        }
    }

    public McpCapabilities Capabilities()
    { lock (gate) { var enabled = connectionId is not null && !revoked; return new(enabled, enabled && sharedJobs.Count > 0, enabled ? "session-authorized" : "disabled"); } }

    internal void Revoke()
    {
        Task requested;
        lock (gate) requested = RevokeCore();
        _ = requested.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // Called with gate held. CancelAsync marks cancellation before scheduling the
    // callbacks, so new work cannot slip in while those callbacks execute.
    private Task RevokeCore()
    {
        if (revoked) return stopRequests;
        revoked = true; revision++;
        stopRequests = Task.WhenAll(sources.Select(source => source.RequestStop()));
        return stopRequests;
    }

    // A revoke is not confirmed until every admitted output is known to have finished.
    internal Task RevokeAndDrain()
    {
        lock (gate)
        {
            var stops = RevokeCore();
            return Task.WhenAll(stops, deliveries == 0 ? Task.CompletedTask : deliveriesDrained!.Task,
                sources.Count == 0 ? Task.CompletedTask : sourcesDrained!.Task);
        }
    }

    internal McpSourceWorkLease BeginSourceWork(string connection, string jobId, long admitted, Guid expectedScope)
    {
        lock (gate)
        {
            ValidateConnection(connection, admitted, expectedScope);
            if (!McpIdentity.IsValid(jobId) || !sharedJobs.Contains(jobId)) throw new McpAccessDeniedException();
            if (sources.Count >= 4) throw new InvalidOperationException("AI 读取繁忙，请稍后重试。");
            var lease = new McpSourceWorkLease(this);
            if (sources.Count == 0) sourcesDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            sources.Add(lease);
            return lease;
        }
    }

    internal void ConfirmSourceFinished(McpSourceWorkLease lease)
    {
        TaskCompletionSource? completed = null;
        lock (gate)
        {
            if (!sources.Remove(lease)) throw new InvalidOperationException("AI 读取状态无法确认。");
            if (sources.Count == 0) completed = sourcesDrained;
        }
        completed?.TrySetResult();
    }

    internal McpDeliveryLease BeginDelivery(string connection, long admitted, Guid expectedScope)
    {
        lock (gate)
        {
            ValidateConnection(connection, admitted, expectedScope);
            if (deliveries >= 4) throw new InvalidOperationException("AI 响应繁忙，请稍后重试。");
            if (deliveries++ == 0) deliveriesDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new McpDeliveryLease(this);
        }
    }

    internal void ConfirmDeliveryFinished()
    {
        TaskCompletionSource? completed = null;
        lock (gate)
        {
            if (deliveries <= 0) throw new InvalidOperationException("AI 响应状态无法确认。");
            if (--deliveries == 0) completed = deliveriesDrained;
        }
        completed?.TrySetResult();
    }

    public async Task<McpStatusReply> ReadStatusAsync(McpStatusRequest request,
        Func<string, CancellationToken, Task<JobInfo>> read, CancellationToken token)
    {
        if (request is null || !McpIdentity.IsValid(request.ConnectionId) ||
            !McpIdentity.IsValid(request.JobId)) throw new ArgumentException("AI 请求无效。");
        long admitted;
        lock (gate) { admitted = revision; Validate(request, admitted); }
        token.ThrowIfCancellationRequested();
        var job = await read(request.JobId, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        Validate(request, admitted);
        if (job is null || job.Id != request.JobId || !Enum.IsDefined(job.Status) ||
            job.Discovered < 0 || job.Processed < 0 || job.Matches < 0 || job.Issues < 0 || job.Undetermined < 0 || job.LastSequence < 0)
            throw new InvalidDataException("任务状态无法确认。");
        return new(this, request, admitted, scopeId, new(job.Id, job.Status, job.Discovered, job.Processed,
            job.Matches, job.Issues, job.Undetermined, job.LastSequence));
    }

    internal void Validate(McpStatusRequest request, long admitted)
    {
        lock (gate)
        {
            ValidateConnection(request.ConnectionId, admitted);
            if (!sharedJobs.Contains(request.JobId)) throw new McpAccessDeniedException();
        }
    }

    internal McpSharedReply ReadShared(McpSharedSearchRequest request)
    {
        if (request is null || !McpIdentity.IsValid(request.ConnectionId) || request.Offset is < 0 or > 1000 ||
            request.PageSize is < 1 or > 100 || request.Revision < 0 || request.ScopeId == Guid.Empty ||
            (request.Revision is null) != (request.ScopeId is null) ||
            request.Offset > 0 && (request.Revision is null || request.ScopeId is null))
            throw new ArgumentException("AI 任务列表请求无效。");
        lock (gate)
        {
            var admitted = revision;
            ValidateConnection(request.ConnectionId, admitted, request.ScopeId);
            if (request.Revision is { } expected && expected != admitted)
                throw new McpAccessDeniedException();
            var ordered = sharedJobs.Order(StringComparer.Ordinal).ToArray();
            if (request.Offset > ordered.Length) throw new ArgumentException("AI 任务列表位置无效。");
            var ids = ordered.Skip(request.Offset).Take(request.PageSize).ToArray();
            var next = request.Offset + ids.Length;
            return new(this, request.ConnectionId, admitted, new(ids, admitted, ordered.Length, next < ordered.Length ? next : null, scopeId));
        }
    }

    internal void ValidateConnection(string requested, long admitted, Guid? expectedScope = null)
    {
        lock (gate)
            if (revoked || revision != admitted || connectionId is null || !StringComparer.Ordinal.Equals(connectionId, requested) ||
                expectedScope is { } expected && expected != scopeId)
                throw new McpAccessDeniedException();
    }
}

// Completion is explicit: caller must observe the real worker and resource release.
internal sealed class McpSourceWorkLease(McpReadBoundary boundary)
{
    private readonly object gate = new();
    private readonly CancellationTokenSource stopping = new();
    private Task? stop;
    private bool finished;
    internal CancellationToken Token { get { lock (gate) { ObjectDisposedException.ThrowIf(finished, this); return stopping.Token; } } }
    internal Task RequestStop()
    {
        lock (gate)
        {
            if (finished) return Task.CompletedTask;
            return stop ??= stopping.CancelAsync();
        }
    }
    internal void ConfirmFinished()
    {
        Task? pending;
        lock (gate)
        {
            if (finished) return;
            finished = true; pending = stop;
        }
        try { boundary.ConfirmSourceFinished(this); }
        finally
        {
            if (pending is null || pending.IsCompleted) stopping.Dispose();
            else _ = pending.ContinueWith(_ => stopping.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}

// No automatic disposal: an uncertain or partially written output must remain unresolved.
internal sealed class McpDeliveryLease(McpReadBoundary boundary)
{
    private int confirmed;
    internal void ConfirmFinished()
    {
        if (Interlocked.Exchange(ref confirmed, 1) == 0) boundary.ConfirmDeliveryFinished();
    }
}

// Specific status result, not an arbitrary authorization callback framework.
public interface IMcpReadReply
{
    void ValidateForSend();
    JsonElement SerializeValidated();
}
public sealed class McpStatusReply : IMcpReadReply
{
    private readonly McpReadBoundary boundary;
    private readonly McpStatusRequest request;
    private readonly long revision;
    private readonly Guid scopeId;
    private readonly McpSearchStatus status;
    internal McpStatusReply(McpReadBoundary boundary, McpStatusRequest request, long revision, Guid scopeId, McpSearchStatus status)
    { this.boundary = boundary; this.request = request; this.revision = revision; this.scopeId = scopeId; this.status = status; }
    public void ValidateForSend() => boundary.Validate(request, revision);
    public JsonElement SerializeValidated()
    { ValidateForSend(); return JsonSerializer.SerializeToElement(new McpGuardedStatus(status, revision, scopeId), Protocol.Json); }
}

public sealed class McpSharedReply : IMcpReadReply
{
    private readonly McpReadBoundary boundary;
    private readonly string connectionId;
    private readonly long revision;
    private readonly McpSharedSearchPage page;
    internal McpSharedReply(McpReadBoundary boundary, string connectionId, long revision, McpSharedSearchPage page)
    { this.boundary = boundary; this.connectionId = connectionId; this.revision = revision; this.page = page; }
    public void ValidateForSend() => boundary.ValidateConnection(connectionId, revision);
    public JsonElement SerializeValidated()
    { ValidateForSend(); return JsonSerializer.SerializeToElement(page, Protocol.Json); }
}
