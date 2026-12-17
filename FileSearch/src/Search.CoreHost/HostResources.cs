using Search.Application;
using Search.Infrastructure.Persistence;
using Search.Infrastructure.Indexing;
using Search.Infrastructure.Reading;
using Search.Infrastructure.Runtime;

namespace Search.CoreHost;

internal sealed class HostResources(FileStream writer)
{
    internal static HostResources? Retained;
    internal bool SafeToFinalize = true;
    internal SqliteResultStore? Store;
    internal CancellationTokenSource? Stopping;
    internal SourceReadLimiter? ReadLimits;
    internal WindowsScanExecution? Execution;
    internal LocalContentReader? Reader;
    internal Search.Infrastructure.Discovery.LinkedSourceRuntime? LinkedSources;
    internal JobCoordinator? Coordinator;
    internal BodyIndexManager? Indexes;
    internal DocumentSnapshotCache? DocumentCache;
    internal SemaphoreSlim? Slots, ReadSlots, QuitAttempt;
    internal Task<bool>? ReaderClose;
    private Task? finalization;

    // Only the top-level owner calls this, after all client and reader work has drained.
    internal Task FinalizeOnceAsync() => finalization ??= Task.Run(FinalizeCore);

    private async Task FinalizeCore()
    {
        // Do not release the writer/database or other owners while link cleanup is unconfirmed.
        if (LinkedSources is not null)
        {
            if (!await LinkedSources.CloseAsync().ConfigureAwait(false)) throw new IOException("链接资源仍在回收，暂不完成Host退出。");
            LinkedSources.Dispose();
        }
        if (Indexes is not null) await Indexes.CloseAsync().ConfigureAwait(false);
        List<Exception> failures = [];
        void Release(IDisposable? value)
        {
            if (value is null) return;
            try { value.Dispose(); }
            catch (Exception error) { failures.Add(error); }
        }
        Release(DocumentCache); Release(QuitAttempt); Release(ReadSlots); Release(Slots);
        Release(Execution); Release(ReadLimits); Release(Stopping); Release(Store);
        if (failures.Count != 0) throw new AggregateException("后台资源释放未完成。", failures);
        writer.Dispose();
        Retained = null;
    }
}
