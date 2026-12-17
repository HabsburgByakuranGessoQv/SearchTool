namespace Search.Application;

/// <summary>FIFO admission of charged payload bytes, not a measurement or cap of process RAM.</summary>
internal sealed class ByteBudget
{
    private readonly object gate = new();
    private readonly LinkedList<Waiter> pending = new();
    private long used, peak, oversizedAdmissions, largestItem;

    internal ByteBudget(long limit)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        Limit = limit;
    }

    internal long Limit { get; }
    internal long Used { get { lock (gate) return used; } }
    internal long Peak { get { lock (gate) return peak; } }
    internal int PendingCount { get { lock (gate) return pending.Count; } }
    internal long OversizedAdmissions { get { lock (gate) return oversizedAdmissions; } }
    internal long LargestItem { get { lock (gate) return largestItem; } }

    internal ValueTask<Lease> AcquireAsync(long weight, CancellationToken cancellationToken)
    {
        if (weight <= 0) throw new ArgumentOutOfRangeException(nameof(weight));
        cancellationToken.ThrowIfCancellationRequested();
        Waiter waiter;
        lock (gate)
        {
            if (pending.Count == 0 && Fits(weight)) return ValueTask.FromResult(Grant(weight));
            waiter = new(this, weight, cancellationToken);
            waiter.Node = pending.AddLast(waiter);
        }
        return WaitAsync(waiter);
    }

    private static async ValueTask<Lease> WaitAsync(Waiter waiter)
    {
        // Register and dispose outside gate: an immediate/in-progress callback also takes gate.
        using var registration = waiter.Token.UnsafeRegister(static state =>
        {
            var value = (Waiter)state!;
            value.Owner.Cancel(value);
        }, waiter);
        return await waiter.Completion.Task.ConfigureAwait(false);
    }

    private bool Fits(long weight) => weight > Limit ? used == 0 : used <= Limit - weight;

    private Lease Grant(long weight)
    {
        used = checked(used + weight);
        peak = Math.Max(peak, used);
        largestItem = Math.Max(largestItem, weight);
        var oversized = weight > Limit;
        if (oversized) oversizedAdmissions = checked(oversizedAdmissions + 1);
        return new(this, weight, oversized);
    }

    private void Drain()
    {
        while (pending.First is { } first && Fits(first.Value.Weight))
        {
            var waiter = first.Value;
            pending.RemoveFirst(); waiter.Node = null;
            waiter.Completion.SetResult(Grant(waiter.Weight));
        }
    }

    private void Cancel(Waiter waiter)
    {
        lock (gate)
        {
            if (waiter.Node is null) return; // Admission won; the caller now owns the lease.
            pending.Remove(waiter.Node); waiter.Node = null;
            waiter.Completion.SetCanceled(waiter.Token);
            Drain();
        }
    }

    private void Release(long weight)
    {
        lock (gate)
        {
            used = checked(used - weight);
            Drain();
        }
    }

    private sealed class Waiter(ByteBudget owner, long weight, CancellationToken token)
    {
        internal ByteBudget Owner { get; } = owner;
        internal long Weight { get; } = weight;
        internal CancellationToken Token { get; } = token;
        internal TaskCompletionSource<Lease> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal LinkedListNode<Waiter>? Node;
    }

    internal sealed class Lease(ByteBudget budget, long weight, bool oversized) : IDisposable
    {
        private ByteBudget? owner = budget;
        internal long Weight { get; } = weight;
        internal bool Oversized { get; } = oversized;
        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Release(Weight);
    }
}
