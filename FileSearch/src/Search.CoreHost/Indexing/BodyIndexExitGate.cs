using Search.Contracts;

namespace Search.CoreHost;

// Adapts only the optional index module to existing exit snapshots. The scan
// coordinator keeps its own generation and confirmation contract unchanged.
internal sealed class BodyIndexExitGate(Func<ExitSnapshot> inspect,
    Func<ExitSnapshot, CancellationToken, Task<ExitStatus>> commit, Func<BodyIndexStatus> indexState)
{
    private readonly object gate = new();
    private readonly Dictionary<long, Saved> snapshots = new();
    private long generation, indexRevision;
    private Task<ExitStatus>? committing;
    private Guid? instance;

    internal T Start<T>(Func<T> operation)
    {
        lock (gate)
        {
            if (committing is not null) throw new InvalidOperationException("退出已经开始，不能再启动索引操作。");
            indexRevision = checked(indexRevision + 1);
            return operation();
        }
    }

    internal ExitSnapshot Inspect()
    {
        lock (gate)
        {
            var scan = inspect();
            instance = scan.InstanceId;
            var active = indexState().Operation is { ResourcesSettled: false };
            var next = checked(++generation);
            if (snapshots.Count >= 32) snapshots.Remove(snapshots.Keys.Min());
            var combined = new ExitSnapshot(scan.InstanceId, next, scan.HasWork || active);
            snapshots.Add(next, new(combined, scan, indexRevision));
            return combined;
        }
    }

    internal Task<ExitStatus> CommitAsync(ExitSnapshot expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            instance ??= inspect().InstanceId;
            var actualInstance = instance.Value;
            if (expected.InstanceId != actualInstance)
                return Task.FromResult(new ExitStatus(actualInstance, ExitState.WrongInstance, 0));
            if (committing is not null)
            {
                // The exit transaction validates the instance for observers.
                if (!snapshots.TryGetValue(expected.Generation, out var known) || known.Combined.InstanceId != expected.InstanceId ||
                    known.Combined != expected)
                    return Task.FromResult(new ExitStatus(expected.InstanceId, ExitState.StateUnknown, 0));
                return commit(known.Scan, token);
            }
            if (!snapshots.TryGetValue(expected.Generation, out var saved) || saved.Combined != expected ||
                saved.IndexRevision != indexRevision || !expected.HasWork && indexState().Operation is { ResourcesSettled: false })
                return Task.FromResult(new ExitStatus(expected.InstanceId, ExitState.WorkChanged, 0));
            token.ThrowIfCancellationRequested();
            // Set the blocker before invoking another component. Await outside
            // the gate so completion never blocks status or cancellation calls.
            var admission = new TaskCompletionSource<ExitStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            committing = admission.Task;
            _ = CompleteAsync(saved.Scan, token, admission);
            return admission.Task;
        }
    }

    private async Task CompleteAsync(ExitSnapshot scan, CancellationToken token, TaskCompletionSource<ExitStatus> reply)
    {
        try
        {
            var result = await commit(scan, token).ConfigureAwait(false);
            if (result.State is ExitState.WorkChanged or ExitState.WrongInstance)
                lock (gate) committing = null;
            reply.TrySetResult(result);
        }
        catch (OperationCanceledException error)
        {
            // Cancellation here was supplied before the existing transaction
            // committed. Its committed pipeline is not request-cancellable.
            lock (gate) committing = null;
            reply.TrySetCanceled(error.CancellationToken);
        }
        catch (Exception error)
        {
            // An uncertain exit result must not reopen index admission.
            reply.TrySetException(error);
        }
    }
    private sealed record Saved(ExitSnapshot Combined, ExitSnapshot Scan, long IndexRevision);
}

