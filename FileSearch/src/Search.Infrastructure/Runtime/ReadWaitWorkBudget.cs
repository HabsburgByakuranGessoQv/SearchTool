using Search.Infrastructure.Reading;

namespace Search.Infrastructure.Runtime;

/// <summary>Excludes quota waits from the work deadline; optionally measures time since actual progress.</summary>
public sealed class ReadWaitWorkBudget : ISourceReadWaitObserver, IDisposable
{
    private readonly object gate = new();
    private readonly TimeProvider clock;
    private readonly TimeSpan workLimit;
    private readonly bool idleTimeout;
    private readonly CancellationTokenSource stopping;
    private readonly ITimer timer;
    private readonly long started;
    private long waitingStarted;
    private TimeSpan waiting;
    private TimeSpan lastProgressWork;
    private long progressVersion;
    private int waiters;
    private bool hasWaited, disposed, deadlineReached, externalCancellation;

    public ReadWaitWorkBudget(CancellationToken cancellationToken)
        : this(cancellationToken, TimeProvider.System, TimeSpan.FromSeconds(60)) { }

    public ReadWaitWorkBudget(CancellationToken cancellationToken, TimeProvider clock, TimeSpan workLimit)
        : this(cancellationToken, clock, workLimit, false) { }

    public ReadWaitWorkBudget(CancellationToken cancellationToken, TimeProvider clock, TimeSpan workLimit, bool idleTimeout = false)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (workLimit <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(workLimit));
        this.clock = clock; this.workLimit = workLimit; this.idleTimeout = idleTimeout;
        stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        started = clock.GetTimestamp();
        timer = clock.CreateTimer(_ => CheckDeadline(), null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
    }

    public CancellationToken Token => stopping.Token;
    public bool HasReadWait { get { lock (gate) return hasWaited; } }
    public bool DeadlineReached { get { lock (gate) return deadlineReached; } }
    public bool IsWaiting { get { lock (gate) return !disposed && waiters > 0; } }
    public long ProgressVersion { get { lock (gate) return progressVersion; } }
    internal TimeSpan WorkElapsed { get { lock (gate) return WorkElapsedCore(clock.GetTimestamp()); } }

    public void ReportProgress()
    {
        bool cancel;
        lock (gate)
        {
            if (disposed || deadlineReached || externalCancellation || stopping.IsCancellationRequested) return;
            var now = clock.GetTimestamp();
            cancel = MarkDeadlineIfReached(now);
            if (!cancel)
            {
                lastProgressWork = WorkElapsedCore(now);
                if (progressVersion < long.MaxValue) progressVersion++;
            }
        }
        if (cancel) Cancel();
    }

    public IDisposable EnterWait()
    {
        bool cancel;
        lock (gate)
        {
            if (disposed || deadlineReached || externalCancellation || stopping.IsCancellationRequested) return EmptyLease.Instance;
            var now = clock.GetTimestamp();
            cancel = MarkDeadlineIfReached(now);
            if (!cancel)
            {
                hasWaited = true;
                if (waiters++ == 0) waitingStarted = now;
                return new WaitLease(this);
            }
        }
        if (cancel) Cancel();
        return EmptyLease.Instance;
    }

    public void Cancel()
    {
        lock (gate) { if (disposed) return; if (!deadlineReached) externalCancellation = true; }
        try { stopping.Cancel(); } catch (ObjectDisposedException) { }
    }

    private TimeSpan WorkElapsedCore(long now)
    {
        var deliberate = waiting + (waiters == 0 ? TimeSpan.Zero : clock.GetElapsedTime(waitingStarted, now));
        var work = clock.GetElapsedTime(started, now) - deliberate;
        return work > TimeSpan.Zero ? work : TimeSpan.Zero;
    }

    private void CheckDeadline()
    {
        bool cancel;
        lock (gate) cancel = MarkDeadlineIfReached(clock.GetTimestamp());
        // Token callbacks can release a quota waiter and re-enter this observer.
        if (cancel) Cancel();
    }

    private bool MarkDeadlineIfReached(long now)
    {
        if (disposed || deadlineReached || externalCancellation || stopping.IsCancellationRequested) return false;
        var work = WorkElapsedCore(now);
        if ((idleTimeout ? work - lastProgressWork : work) < workLimit) return false;
        deadlineReached = true;
        return true;
    }

    private void LeaveWait()
    {
        lock (gate)
        {
            if (disposed) return;
            if (--waiters == 0) waiting += clock.GetElapsedTime(waitingStarted, clock.GetTimestamp());
        }
    }

    public void Dispose()
    {
        lock (gate) { if (disposed) return; disposed = true; }
        timer.Dispose(); stopping.Dispose();
    }

    private sealed class WaitLease(ReadWaitWorkBudget owner) : IDisposable
    {
        private ReadWaitWorkBudget? current = owner;
        public void Dispose() => Interlocked.Exchange(ref current, null)?.LeaveWait();
    }
    private sealed class EmptyLease : IDisposable
    {
        internal static readonly EmptyLease Instance = new();
        public void Dispose() { }
    }
}
