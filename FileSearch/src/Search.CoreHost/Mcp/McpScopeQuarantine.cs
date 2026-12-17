using Search.Application;

namespace Search.CoreHost;

// Keep failed releases reachable and deny further approvals; process shutdown
// must not report a clean drain while any scope release is uncertain.
internal sealed class McpScopeQuarantine
{
    private readonly object gate = new();
    private readonly List<IMcpAuthorizationScope> retained = [];
    private readonly Action? onFailure;
    private Exception? failure;

    internal McpScopeQuarantine(Action? onFailure = null) => this.onFailure = onFailure;

    internal void ReleaseOrRetain(IMcpAuthorizationScope scope)
    {
        try { scope.Dispose(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (gate) { retained.Add(scope); Fail(error); }
            throw new IOException("授权范围释放无法确认。", error);
        }
    }

    internal void MarkUncertain(Exception error) { lock (gate) Fail(error); }
    internal void EnsureSafe() { lock (gate) if (failure is not null) throw new IOException("授权范围释放无法确认。", failure); }
    internal void Commit(Action action)
    {
        lock (gate)
        {
            if (failure is not null) throw new IOException("授权范围释放无法确认。", failure);
            action();
        }
    }
    private void Fail(Exception error)
    {
        if (failure is not null) return;
        failure = error;
        onFailure?.Invoke();
    }
    internal async Task AfterDrainAsync(Task drain) { await drain.ConfigureAwait(false); EnsureSafe(); }
}
