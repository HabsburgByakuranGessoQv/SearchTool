namespace Search.Infrastructure.Reading;

public interface ISourceReadWaitObserver
{
    IDisposable EnterWait();
    void ReportProgress() { }
}

/// <summary>Reports quota waits and actual progress in the current operation.</summary>
public static class SourceReadWaitContext
{
    private static readonly AsyncLocal<Frame?> Current = new();

    public static IDisposable Observe(ISourceReadWaitObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var frame = new Frame(observer, Current.Value);
        Current.Value = frame;
        return frame;
    }

    internal static IDisposable? EnterWaitCurrent()
    {
        var frame = Current.Value;
        return frame is { Disposed: false } ? frame.Observer.EnterWait() : null;
    }

    public static void ReportProgress()
    {
        var frame = Current.Value;
        if (frame is { Disposed: false }) frame.Observer.ReportProgress();
    }

    private sealed class Frame(ISourceReadWaitObserver observer, Frame? parent) : IDisposable
    {
        private int disposed;
        internal ISourceReadWaitObserver Observer { get; } = observer;
        internal Frame? Parent { get; } = parent;
        internal bool Disposed => Volatile.Read(ref disposed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0 || !ReferenceEquals(Current.Value, this)) return;
            Current.Value = Parent;
        }
    }
}
