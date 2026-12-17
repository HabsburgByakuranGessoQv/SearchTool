using Search.Contracts;

namespace Search.Infrastructure.Reading.Converters;

// Ephemeral authority, not serialized approval. Host composition must supply the
// explicit decision; loading a definition, asset hash or result cannot do so.
internal sealed record FrozenConverterSelection(long Revision, string Extension, string PlanSha256);

internal sealed class ConverterPolicyAuthority : IDisposable
{
    private readonly object gate = new();
    private Dictionary<string, ExternalConverterPlan> approved = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Admission> active = [];
    private long revision;
    private bool enabled, closed;
    internal long Revision { get { lock (gate) return revision; } }
    internal bool Enabled { get { lock (gate) return !closed && enabled; } }

    internal long ReplaceApproved(long expectedRevision, bool enable, IEnumerable<ExternalConverterPlan> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        var next = new Dictionary<string, ExternalConverterPlan>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions)
        {
            if (next.Count >= 64) throw new ArgumentException("转换器批准数量超过限制。");
            var plan = ExternalConverterContract.Copy(definition);
            if (!next.TryAdd(plan.Extension, plan)) throw new ArgumentException("一个类型只能批准一个转换器。");
        }
        Admission[] revoked; long current;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (revision != expectedRevision) throw new InvalidOperationException("转换器批准已变化，请重新复核。");
            current = checked(revision + 1);
            approved = next; enabled = enable; revision = current;
            revoked = active.ToArray(); foreach (var item in revoked) item.Revoked = true;
        }
        CancelAll(revoked); // never run cancellation callbacks under authority lock
        return current;
    }

    internal FrozenConverterSelection Capture(string extension)
    {
        lock (gate)
        {
            var plan = Select(extension);
            return new(revision, plan.Extension, ExternalConverterContract.Digest(plan));
        }
    }
    internal Admission Begin(FrozenConverterSelection selection, ExternalConverterPlan requested)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var plan = ExternalConverterContract.Copy(requested);
        var digest = ExternalConverterContract.Digest(plan);
        lock (gate)
        {
            var current = Select(plan.Extension);
            if (selection.Revision != revision || selection.Extension != plan.Extension || selection.PlanSha256 != digest ||
                digest != ExternalConverterContract.Digest(current))
                throw new InvalidOperationException("转换器搜索意图与当前批准不符。");
            if (active.Count >= 64) throw new IOException("转换器接入达到预算。");
            var admission = new Admission(this, current, revision); active.Add(admission); return admission;
        }
    }
    internal ExternalConverterPlan CopyCurrentPlan(FrozenConverterSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        lock (gate)
        {
            var plan = Select(selection.Extension);
            if (selection.Revision != revision || selection.PlanSha256 != ExternalConverterContract.Digest(plan))
                throw new InvalidOperationException("转换器批准在选择后变化。");
            return ExternalConverterContract.Copy(plan);
        }
    }
    private ExternalConverterPlan Select(string extension)
    {
        ObjectDisposedException.ThrowIf(closed, this);
        if (!enabled || !approved.TryGetValue(extension, out var plan))
            throw new InvalidOperationException("此类型转换器未获当前批准，未回退其他读取器。");
        return plan;
    }
    public void Dispose()
    {
        Admission[] revoked;
        lock (gate)
        {
            if (closed) return;
            closed = true; enabled = false; approved.Clear();
            revoked = active.ToArray(); foreach (var item in revoked) item.Revoked = true;
        }
        CancelAll(revoked);
    }
    private static void CancelAll(Admission[] values)
    {
        List<Exception>? errors = null;
        foreach (var value in values)
            try { value.Cancel(); } catch (Exception error) { (errors ??= []).Add(error); }
        if (errors is not null) throw new IOException("批准已撤销，部分取消通知失败；不得恢复旧批准或声称进程已退出。", new AggregateException(errors));
    }

    internal sealed class Admission : IDisposable
    {
        private readonly ConverterPolicyAuthority owner;
        private readonly ExternalConverterPlan plan;
        private readonly long revision;
        private readonly CancellationTokenSource cancellation = new();
        private readonly object cancellationGate = new();
        private int cancellationUsers;
        private bool disposed, disposeCancellation, claimed;
        internal bool Revoked; // owner.gate only
        internal CancellationToken Token { get; }
        internal ExternalConverterPlan Plan => ExternalConverterContract.Copy(plan);
        internal Admission(ConverterPolicyAuthority owner, ExternalConverterPlan plan, long revision)
        { this.owner = owner; this.plan = ExternalConverterContract.Copy(plan); this.revision = revision; Token = cancellation.Token; }
        internal void Confirm()
        {
            lock (owner.gate)
                if (disposed || Revoked || owner.closed || owner.revision != revision || !owner.active.Contains(this))
                    throw new InvalidOperationException("转换器执行期间批准改变，结果不得发布。");
        }
        internal void Claim()
        {
            lock (owner.gate)
            {
                Confirm();
                if (claimed) throw new InvalidOperationException("转换器接入只能执行一次。");
                claimed = true;
            }
        }
        internal void Cancel()
        {
            lock (cancellationGate) { if (disposeCancellation) return; cancellationUsers++; }
            try { cancellation.Cancel(); }
            finally
            { lock (cancellationGate) if (--cancellationUsers == 0 && disposeCancellation) cancellation.Dispose(); }
        }
        public void Dispose()
        {
            lock (owner.gate) { if (disposed) return; disposed = true; owner.active.Remove(this); }
            // An abandoned admission cancels its work too. Never leave a still
            // running conversion merely because its caller released the handle.
            try { Cancel(); }
            finally
            { lock (cancellationGate) { disposeCancellation = true; if (cancellationUsers == 0) cancellation.Dispose(); } }
        }
    }
}
