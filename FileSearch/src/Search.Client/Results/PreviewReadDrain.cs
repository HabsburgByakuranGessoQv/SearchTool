namespace Search.Client;

// Keep cancelled reads registered until their final response or an unknown state.
internal sealed class PreviewReadDrain
{
    private readonly object gate = new();
    private int active;
    private bool paused, cleanupUnconfirmed;
    private TaskCompletionSource<bool>? drained;

    internal IDisposable Enter()
    {
        lock (gate)
        {
            if (paused) throw new IOException("正在准备退出，请稍后重试。");
            active = checked(active + 1);
            return new Lease(this);
        }
    }

    internal void MarkCleanupUnconfirmed() { lock (gate) cleanupUnconfirmed = true; }

    internal Task<bool> Pause()
    {
        lock (gate)
        {
            if (paused) return drained!.Task;
            paused = true;
            drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (active == 0) drained.TrySetResult(!cleanupUnconfirmed);
            return drained.Task;
        }
    }

    internal void Resume(bool warningReported)
    {
        lock (gate)
        {
            if (!paused) return;
            if (active != 0) throw new InvalidOperationException("预览读取尚未结束。");
            paused = false;
            if (warningReported) cleanupUnconfirmed = false;
            drained = null;
        }
    }

    private void Leave()
    {
        lock (gate) if (--active == 0 && paused) drained!.TrySetResult(!cleanupUnconfirmed);
    }

    private sealed class Lease(PreviewReadDrain owner) : IDisposable
    {
        private PreviewReadDrain? current = owner;
        public void Dispose() => Interlocked.Exchange(ref current, null)?.Leave();
    }
}
