namespace Search.Infrastructure.Reading.Filters;

// Ephemeral host capability. A serialized identity or observed registration cannot
// create an admission. Replacing/closing policy invalidates all old selections.
internal sealed record FrozenFilterSelection(long Revision, FilterModuleApproval Module);

internal sealed class FilterPolicyAuthority : IDisposable
{
    private readonly object gate = new();
    private FilterExecutionPolicy policy = new(false, []);
    private readonly HashSet<Admission> active = [];
    private long revision;
    private bool closed;

    internal long Revision { get { lock (gate) return revision; } }
    internal bool Enabled { get { lock (gate) return !closed && policy.Enabled; } }

    // Called only after a separate, explicit host approval/configuration decision.
    // This class performs no registry discovery, file import or implicit approval.
    internal long ReplaceApproved(long expectedRevision, FilterExecutionPolicy approved)
    {
        ArgumentNullException.ThrowIfNull(approved);
        Admission[] revoked; long next;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (expectedRevision != revision) throw new InvalidOperationException("IFilter配置已变化，请重新核对后操作。");
            next = checked(revision + 1);
            policy = approved; revision = next;
            revoked = active.ToArray();
            foreach (var operation in revoked) operation.Revoked = true;
        }
        CancelAll(revoked);
        return next;
    }
    internal FrozenFilterSelection Capture(string extension)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            return new(revision, policy.Select(extension));
        }
    }
    internal Admission Begin(FrozenFilterSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.Module is null) throw new ArgumentException("冻结的IFilter模块缺失。");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (selection.Revision != revision || selection.Module != policy.Select(selection.Module.Extension))
                throw new InvalidOperationException("冻结的IFilter选择与当前批准配置不一致。");
            if (active.Count >= 64) throw new IOException("IFilter读取接入达到预算。");
            var admission = new Admission(this, policy, revision);
            active.Add(admission); return admission;
        }
    }
    public void Dispose()
    {
        Admission[] revoked;
        lock (gate)
        {
            if (closed) return;
            closed = true; revoked = active.ToArray();
            foreach (var operation in revoked) operation.Revoked = true;
        }
        CancelAll(revoked);
    }
    private static void CancelAll(Admission[] operations)
    {
        List<Exception>? failures = null;
        foreach (var operation in operations)
            try { operation.Cancel(); }
            catch (Exception error) { (failures ??= []).Add(error); }
        if (failures is not null)
            throw new IOException("IFilter配置已撤销，但部分取消通知失败；不得恢复旧批准或声称所有进程已退出。", new AggregateException(failures));
    }

    internal sealed class Admission : IDisposable
    {
        private readonly FilterPolicyAuthority owner;
        private readonly CancellationTokenSource cancellation = new();
        private readonly object cancellationGate = new();
        private readonly long admittedRevision;
        private bool disposed;
        private bool disposeCancellation;
        private int cancellationUsers;
        internal bool Revoked; // owner.gate only
        internal FilterExecutionPolicy Policy { get; }
        internal CancellationToken Token { get; }

        internal Admission(FilterPolicyAuthority owner, FilterExecutionPolicy policy, long revision)
        { this.owner = owner; Policy = policy; admittedRevision = revision; Token = cancellation.Token; }

        internal void Confirm()
        {
            lock (owner.gate)
                if (disposed || Revoked || owner.closed || owner.revision != admittedRevision)
                    throw new InvalidOperationException("IFilter执行期间批准配置已改变，结果未发布。");
        }
        internal void Cancel()
        {
            lock (cancellationGate)
            {
                if (disposeCancellation) return;
                cancellationUsers++;
            }
            try { cancellation.Cancel(); }
            finally
            {
                lock (cancellationGate)
                    if (--cancellationUsers == 0 && disposeCancellation) cancellation.Dispose();
            }
        }
        public void Dispose()
        {
            // No owner lock held while disposing token registrations/callback state.
            lock (owner.gate)
            {
                if (disposed) return;
                disposed = true; owner.active.Remove(this);
            }
            lock (cancellationGate)
            {
                disposeCancellation = true;
                if (cancellationUsers == 0) cancellation.Dispose();
            }
        }
    }
}
