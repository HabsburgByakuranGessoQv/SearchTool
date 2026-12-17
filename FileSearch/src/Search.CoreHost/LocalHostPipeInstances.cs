using System.IO.Pipes;

namespace Search.CoreHost;

internal sealed class LocalHostPipeInstances(string name)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private int open;
    private Exception? closeFailure;

    internal async ValueTask<Lease> CreateAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (closeFailure is not null) throw new IOException("管道关闭状态无法确认。", closeFailure);
            var pipe = LocalHostPipe.Create(name, firstInstance: open == 0);
            try
            {
                var lease = new Lease(this, pipe);
                open++;
                return lease;
            }
            catch (Exception error)
            {
                try { await pipe.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { closeFailure = cleanup; throw new AggregateException(error, cleanup); }
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private async ValueTask CloseAsync(NamedPipeServerStream pipe)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            try { await pipe.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { closeFailure = error; throw; }
            open--;
        }
        finally { gate.Release(); }
    }

    internal async ValueTask EnsureClosedAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (closeFailure is not null || open != 0)
                throw new IOException("管道关闭状态无法确认。", closeFailure);
        }
        finally { gate.Release(); }
    }

    internal sealed class Lease(LocalHostPipeInstances owner, NamedPipeServerStream stream) : IAsyncDisposable
    {
        private LocalHostPipeInstances? owner = owner;
        internal NamedPipeServerStream Stream { get; } = stream;

        public ValueTask DisposeAsync()
        {
            var current = Interlocked.Exchange(ref owner, null)
                ?? throw new InvalidOperationException("Pipe lease was already released.");
            return current.CloseAsync(Stream);
        }
    }
}
