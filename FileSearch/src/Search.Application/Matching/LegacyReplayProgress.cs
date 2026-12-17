namespace Search.Application;

// Scoped to one host request; no observer is installed during ordinary scans.
internal static class LegacyReplayProgress
{
    private static readonly AsyncLocal<Frame?> Current = new();

    internal static IDisposable Observe(Action report, Func<IDisposable>? enterWait = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        var frame = new Frame(report, enterWait, Current.Value);
        Current.Value = frame;
        return frame;
    }

    internal static void Report()
    {
        var frame = Current.Value;
        if (frame is { Disposed: false }) frame.Callback();
    }

    internal static IDisposable? EnterWait()
    {
        var frame = Current.Value;
        return frame is { Disposed: false } ? frame.EnterWait?.Invoke() : null;
    }

    private sealed class Frame(Action callback, Func<IDisposable>? enterWait, Frame? parent) : IDisposable
    {
        private int disposed;
        internal Action Callback { get; } = callback;
        internal Func<IDisposable>? EnterWait { get; } = enterWait;
        internal bool Disposed => Volatile.Read(ref disposed) != 0;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0 && ReferenceEquals(Current.Value, this))
                Current.Value = parent;
        }
    }
}
