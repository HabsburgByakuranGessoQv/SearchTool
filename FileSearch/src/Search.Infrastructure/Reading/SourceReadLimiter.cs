namespace Search.Infrastructure.Reading;

public interface ISourceReadLimiter
{
    int Read(Stream source, Span<byte> buffer, CancellationToken cancellationToken);
    ValueTask<int> ReadAsync(Stream source, Memory<byte> buffer, CancellationToken cancellationToken);
}

/// <summary>One shared source-read token bucket. Limits admission, not physical disk operations.</summary>
public sealed class SourceReadLimiter : ISourceReadLimiter, IDisposable
{
    internal const int MaximumReadBytes = 16 * 1024;
    private readonly object gate = new();
    private readonly HashSet<Scope> scopes = [];
    private readonly LinkedList<Waiter> waiting = [];
    private readonly TimeProvider time;
    private readonly ulong frequency;
    private readonly Action<SourceReadObservation>? observe;
    private TaskCompletionSource<bool> changed = Pulse();
    private bool pumping, disposed, sampledTime;
    private long bytesPerSecond, lastTimestamp, epoch, reservationId;
    private UInt128 available, capacity;

    public static ISourceReadLimiter Unlimited { get; } = new UnlimitedReader();
    public SourceReadLimiter() : this(TimeProvider.System) { }

    internal SourceReadLimiter(TimeProvider time, Action<SourceReadObservation>? observe = null)
    {
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        if (time.TimestampFrequency <= 0) throw new ArgumentException("A monotonic clock frequency is required.", nameof(time));
        frequency = checked((ulong)time.TimestampFrequency);
        this.observe = observe;
    }

    public void Validate(int? megabytesPerSecond)
    {
        if (megabytesPerSecond is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(megabytesPerSecond), "读取速度上限应为1到1024 MB/s。");
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);
    }

    public IDisposable? Enter(int? megabytesPerSecond)
    {
        Validate(megabytesPerSecond);
        if (megabytesPerSecond is null) return null;
        var scope = new Scope(this, checked((long)megabytesPerSecond.Value * 1024 * 1024));
        var now = time.GetTimestamp();
        TaskCompletionSource<bool>? wake;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            scopes.Add(scope);
            ChangeRate(now);
            wake = NotifyLocked();
        }
        wake?.TrySetResult(true);
        return scope;
    }

    public int Read(Stream source, Span<byte> buffer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);
        if (buffer.Length == 0 || Volatile.Read(ref bytesPerSecond) == 0) return source.Read(buffer);
        var pending = Acquire(Math.Min(buffer.Length, MaximumReadBytes), cancellationToken);
        var permit = pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
        var actual = 0;
        var failed = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            actual = source.Read(buffer[..permit.Count]);
            failed = false;
            return actual;
        }
        finally { Return(permit, actual, failed); }
    }

    public ValueTask<int> ReadAsync(Stream source, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);
        if (buffer.Length == 0 || Volatile.Read(ref bytesPerSecond) == 0) return source.ReadAsync(buffer, cancellationToken);
        return ReadLimitedAsync(source, buffer, cancellationToken);
    }

    private async ValueTask<int> ReadLimitedAsync(Stream source, Memory<byte> buffer, CancellationToken token)
    {
        var permit = await Acquire(Math.Min(buffer.Length, MaximumReadBytes), token).ConfigureAwait(false);
        var actual = 0;
        var failed = true;
        try
        {
            token.ThrowIfCancellationRequested();
            actual = await source.ReadAsync(buffer[..permit.Count], token).ConfigureAwait(false);
            failed = false;
            return actual;
        }
        finally { Return(permit, actual, failed); }
    }

    private ValueTask<Permit> Acquire(int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var now = time.GetTimestamp();
        Waiter waiter;
        bool start;
        TaskCompletionSource<bool>? wake;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Refill(now);
            if (bytesPerSecond == 0) return ValueTask.FromResult(new Permit(count));
            if (waiting.Count == 0 && available >= Units(count))
                return ValueTask.FromResult(Grant(count));
            waiter = new Waiter(this, count, token);
            waiter.Node = waiting.AddLast(waiter);
            start = !pumping;
            pumping = true;
            wake = NotifyLocked();
        }
        wake?.TrySetResult(true);
        if (start)
        {
            if (ExecutionContext.IsFlowSuppressed()) _ = Task.Run(PumpAsync);
            else { using (ExecutionContext.SuppressFlow()) _ = Task.Run(PumpAsync); }
        }
        return Await(waiter);
    }

    private async ValueTask<Permit> Await(Waiter waiter)
    {
        using var registration = waiter.Token.UnsafeRegister(static value =>
        {
            var pending = (Waiter)value!;
            pending.Owner.Cancel(pending);
        }, waiter);
        Permit permit = default;
        var granted = false;
        try
        {
            using (waiter.Completion.Task.IsCompleted ? null : SourceReadWaitContext.EnterWaitCurrent())
            {
                permit = await waiter.Completion.Task.ConfigureAwait(false);
                granted = true;
            }
            return permit;
        }
        catch
        {
            Cancel(waiter);
            if (!granted)
            {
                try { permit = await waiter.Completion.Task.ConfigureAwait(false); granted = true; }
                catch { }
            }
            if (granted) Return(permit, 0, true);
            throw;
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            while (true)
            {
                if (Volatile.Read(ref disposed)) return;
                var grants = new List<(Waiter Waiter, Permit Permit)>();
                var now = time.GetTimestamp();
                Task? wake = null;
                TimeSpan delay = default;
                lock (gate)
                {
                    Refill(now);
                    while (waiting.First is { } first && (bytesPerSecond == 0 || available >= Units(first.Value.Count)))
                    {
                        var waiter = first.Value;
                        waiting.RemoveFirst(); waiter.Node = null;
                        grants.Add((waiter, bytesPerSecond == 0 ? new Permit(waiter.Count) : Grant(waiter.Count)));
                    }
                    if (waiting.First is null) pumping = false;
                    else
                    {
                        wake = changed.Task;
                        var missing = Units(waiting.First.Value.Count) - available;
                        var denominator = (UInt128)(ulong)bytesPerSecond * frequency;
                        // Task.Delay truncates TimeSpan to milliseconds; round up so a positive deficit cannot spin.
                        var milliseconds = (missing * 1000u + denominator - 1) / denominator;
                        delay = TimeSpan.FromTicks(checked((long)milliseconds * TimeSpan.TicksPerMillisecond));
                    }
                }
                foreach (var grant in grants) grant.Waiter.Completion.TrySetResult(grant.Permit);
                if (wake is null) return;
                using var stopping = new CancellationTokenSource();
                var elapsed = Task.Delay(delay, time, stopping.Token);
                await Task.WhenAny(wake, elapsed).ConfigureAwait(false);
                await stopping.CancelAsync().ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            Waiter[] pending;
            lock (gate)
            {
                pending = waiting.ToArray(); waiting.Clear(); pumping = false;
                foreach (var waiter in pending) waiter.Node = null;
            }
            foreach (var waiter in pending) waiter.Completion.TrySetException(error);
        }
    }

    private Permit Grant(int count)
    {
        available -= Units(count);
        return new(count, epoch, lastTimestamp, bytesPerSecond, checked((long)(capacity / frequency)), unchecked(++reservationId));
    }

    private void Return(Permit permit, int actual, bool failed)
    {
        if ((uint)actual > (uint)permit.Count) actual = 0;
        var unused = permit.Count - actual;
        TaskCompletionSource<bool>? wake = null;
        if (unused > 0 && permit.Epoch != 0 && !Volatile.Read(ref disposed))
        {
            var now = time.GetTimestamp();
            lock (gate)
            {
                if (!disposed && permit.Epoch == epoch && bytesPerSecond != 0)
                {
                    Refill(now);
                    available = UInt128.Min(capacity, available + Units(unused));
                    wake = NotifyLocked();
                }
            }
        }
        wake?.TrySetResult(true);
        if (permit.Epoch != 0) observe?.Invoke(new(permit.Id, permit.Timestamp, permit.Rate, permit.Burst, permit.Epoch, permit.Count, actual, failed));
    }

    private void Cancel(Waiter waiter)
    {
        TaskCompletionSource<bool>? wake;
        lock (gate)
        {
            if (waiter.Node is null) return;
            waiting.Remove(waiter.Node); waiter.Node = null;
            wake = NotifyLocked();
        }
        waiter.Completion.TrySetCanceled(waiter.Token);
        wake?.TrySetResult(true);
    }

    private void Leave(Scope scope)
    {
        if (Volatile.Read(ref scope.Released)) return;
        var now = time.GetTimestamp();
        TaskCompletionSource<bool>? wake;
        lock (gate)
        {
            if (!scopes.Remove(scope)) return;
            Volatile.Write(ref scope.Released, true);
            ChangeRate(now);
            wake = NotifyLocked();
        }
        wake?.TrySetResult(true);
    }

    private void ChangeRate(long now)
    {
        Refill(now);
        var next = scopes.Count == 0 ? 0 : scopes.Min(scope => scope.Rate);
        if (next == bytesPerSecond) return;
        var previous = bytesPerSecond;
        var burst = Math.Max(MaximumReadBytes, next / 10);
        capacity = next == 0 ? 0 : Units(burst);
        if (previous == 0 || next == 0)
        {
            epoch = unchecked(epoch + 1);
            if (epoch == 0) epoch = 1;
            available = capacity;
        }
        else available = UInt128.Min(available, capacity);
        Volatile.Write(ref bytesPerSecond, next);
    }

    private void Refill(long now)
    {
        if (!sampledTime) { lastTimestamp = now; sampledTime = true; return; }
        var elapsed = unchecked(now - lastTimestamp);
        if (elapsed <= 0) return;
        if (bytesPerSecond != 0)
            available = UInt128.Min(capacity, available + (UInt128)(ulong)elapsed * (ulong)bytesPerSecond);
        lastTimestamp = now;
    }

    // Integer byte×clock-frequency units prevent floating-point drift from granting an extra byte.
    private UInt128 Units(long bytes) => (UInt128)(ulong)bytes * frequency;
    private TaskCompletionSource<bool>? NotifyLocked()
    {
        if (!pumping) return null;
        var previous = changed; changed = Pulse(); return previous;
    }
    private static TaskCompletionSource<bool> Pulse() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal long BytesPerSecond => Volatile.Read(ref bytesPerSecond);
    internal int PendingCount { get { lock (gate) return waiting.Count; } }

    public void Dispose()
    {
        Waiter[] pending;
        TaskCompletionSource<bool> wake;
        lock (gate)
        {
            if (disposed) return;
            Volatile.Write(ref disposed, true);
            pending = waiting.ToArray(); waiting.Clear();
            foreach (var waiter in pending) waiter.Node = null;
            foreach (var scope in scopes) Volatile.Write(ref scope.Released, true);
            scopes.Clear(); available = capacity = 0; pumping = false;
            Volatile.Write(ref bytesPerSecond, 0);
            wake = changed; changed = Pulse();
        }
        foreach (var waiter in pending) waiter.Completion.TrySetException(new ObjectDisposedException(nameof(SourceReadLimiter)));
        wake.TrySetResult(true);
    }

    private readonly record struct Permit(int Count, long Epoch = 0, long Timestamp = 0, long Rate = 0, long Burst = 0, long Id = 0);
    private sealed class Scope(SourceReadLimiter owner, long rate) : IDisposable
    {
        internal readonly long Rate = rate;
        internal bool Released;
        public void Dispose() => owner.Leave(this);
    }
    private sealed class Waiter(SourceReadLimiter owner, int count, CancellationToken token)
    {
        internal SourceReadLimiter Owner { get; } = owner;
        internal int Count { get; } = count;
        internal CancellationToken Token { get; } = token;
        internal TaskCompletionSource<Permit> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal LinkedListNode<Waiter>? Node;
    }
    private sealed class UnlimitedReader : ISourceReadLimiter
    {
        public int Read(Stream source, Span<byte> buffer, CancellationToken cancellationToken)
        { cancellationToken.ThrowIfCancellationRequested(); return source.Read(buffer); }
        public ValueTask<int> ReadAsync(Stream source, Memory<byte> buffer, CancellationToken cancellationToken)
        { cancellationToken.ThrowIfCancellationRequested(); return source.ReadAsync(buffer, cancellationToken); }
    }
}

internal readonly record struct SourceReadObservation(long ReservationId, long Timestamp, long BytesPerSecond,
    long BurstBytes, long Epoch, int ReservedBytes, int ReturnedBytes, bool Failed);
