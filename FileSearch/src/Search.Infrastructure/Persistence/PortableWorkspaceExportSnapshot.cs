using System.Runtime.CompilerServices;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

// Owns only an isolated, read-only temporary database. No live query lease is
// held while a slow output or disconnected client consumes the captured data.
public sealed class PortableWorkspaceExportSnapshot : IDisposable
{
    private readonly PortableWorkspaceStaging stage;
    private readonly PortableWorkspaceHeader header;
    private readonly string[] jobs;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool disposed;

    internal PortableWorkspaceExportSnapshot(PortableWorkspaceStaging stage, PortableWorkspaceHeader header, string[] jobs)
    { this.stage = stage; this.header = header; this.jobs = jobs; }

    public PortableSessionSummary[] Summaries(CancellationToken token = default)
    {
        gate.Wait(token);
        try { ObjectDisposedException.ThrowIf(disposed, this); return stage.Summaries(token); }
        finally { gate.Release(); }
    }

    // Only this returned receipt proves a complete output archive. The caller
    // still owns its destination and is responsible for atomic publication.
    public async Task<PortableWorkspaceReceipt> WriteAsync(Stream destination, CancellationToken token = default, Action<long>? progress = null)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return await PortableWorkspaceArchive.WriteAsync(destination, Records(token, progress), token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async IAsyncEnumerable<PortableWorkspaceRecord> Records([EnumeratorCancellation] CancellationToken token, Action<long>? progress)
    {
        token.ThrowIfCancellationRequested();
        long written = 0;
        yield return new() { Kind = "header", Header = header };
        progress?.Invoke(++written);
        foreach (var job in jobs)
        {
            token.ThrowIfCancellationRequested();
            yield return new() { Kind = "session", Session = stage.ReadSession(job, token) };
            progress?.Invoke(++written);
            foreach (var result in stage.ReadRecords(job, cancellationToken: token))
            {
                yield return new() { Kind = "result", Result = result };
                progress?.Invoke(++written);
            }
        }
        await Task.CompletedTask;
    }

    public void Dispose()
    {
        gate.Wait();
        try { if (!disposed) { disposed = true; stage.Dispose(); } }
        finally { gate.Release(); }
    }
}
