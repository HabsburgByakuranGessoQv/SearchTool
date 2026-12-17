namespace Search.CoreHost;

internal sealed class ReaderRequestDrainingException() : IOException("正在准备退出，请稍后重试。");
internal sealed class ReaderShutdownPendingException(string message, Exception? inner = null) : IOException(message, inner);

// Dispatch owns each admission through the complete source-reading operation.
internal sealed class ReaderRequestDrain
{
    private readonly object gate = new();
    private TaskCompletionSource? idle;
    private int active;
    private bool paused;

    internal IDisposable Enter()
    {
        lock (gate)
        {
            if (paused) throw new ReaderRequestDrainingException();
            var admission = new Admission(this);
            var nextIdle = active == 0 ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            active = checked(active + 1);
            if (nextIdle is not null) idle = nextIdle;
            return admission;
        }
    }

    internal Task Pause()
    {
        lock (gate)
        {
            paused = true;
            return active == 0 ? Task.CompletedTask : idle!.Task;
        }
    }

    internal void Resume() { lock (gate) paused = false; }

    private void Leave()
    {
        lock (gate)
        {
            if (--active == 0) idle!.TrySetResult();
        }
    }

    private sealed class Admission(ReaderRequestDrain owner) : IDisposable
    {
        private ReaderRequestDrain? current = owner;
        public void Dispose() => Interlocked.Exchange(ref current, null)?.Leave();
    }
}
