using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Search.Contracts;

namespace Search.Application.Indexing;

// Optional ephemeral searches reuse the ordinary coordinator and final matcher.
// One query at a time; replacing callers cancel and await actual drain, never
// leave detached scans or create a durable task for every keystroke.
internal sealed class BodyIndexQueryExecutor
{
    private readonly IFileDiscovery discovery;
    private readonly IContentReader reader;
    private readonly IIndexScanAcceleration acceleration;
    private readonly IFileHasher? hasher;
    private readonly IScanExecution? execution;
    private readonly Func<BodyIndexScanSnapshot[]> selected;
    private readonly Func<string, string, bool> stillSelected;
    private readonly SemaphoreSlim slot = new(1, 1);

    internal BodyIndexQueryExecutor(IFileDiscovery discovery, IContentReader reader, IIndexScanAcceleration acceleration,
        Func<BodyIndexScanSnapshot[]> selected, Func<string, string, bool> stillSelected,
        IFileHasher? hasher = null, IScanExecution? execution = null)
    {
        this.discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        this.reader = reader ?? throw new ArgumentNullException(nameof(reader));
        this.acceleration = acceleration ?? throw new ArgumentNullException(nameof(acceleration));
        this.selected = selected ?? throw new ArgumentNullException(nameof(selected));
        this.stillSelected = stillSelected ?? throw new ArgumentNullException(nameof(stillSelected));
        this.hasher = hasher; this.execution = execution;
    }

    internal async Task<BodyIndexQueryResult> ExecuteAsync(BodyIndexQueryCommand original, CancellationToken cancellationToken)
    {
        var command = BodyIndexQueryContract.Copy(original);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var frozen = RequestSnapshot.Create(command.Request, token).Request;
        if (BodyIndexLiteralQuery.FromRequest(frozen, token) is null)
            throw new ArgumentException("输入预查只支持普通临时词语条件，复杂条件请使用正式扫描。");
        await slot.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var snapshots = selected();
            if (snapshots.Length == 0) throw new InvalidOperationException("请先明确选用本机索引再启用输入预查。");
            var selection = BodyIndexSelection.Create(snapshots);
            var identities = selection.Snapshots.Select(item =>
                new BodyIndexQueryGeneration(item.Definition.Id, item.Generation.GenerationId)).ToArray();
            if (!Current()) throw new IOException("索引选择已变化，请重新预查。");
            using var memory = new BodyIndexQueryMemoryStore();
            var coordinator = new JobCoordinator(memory, new LimitedDiscovery(discovery), reader, fileHasher: hasher, execution: execution)
            { IndexAcceleration = acceleration };
            Exception? failure = null;
            BodyIndexQueryResult? result = null;
            try
            {
                token.ThrowIfCancellationRequested();
                var job = coordinator.Start(frozen, command.RequestId);
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    job = coordinator.GetJob(job.Id, token);
                    if (job.Status is JobStatus.Completed or JobStatus.CompletedWithIssues)
                    { result = memory.Snapshot(command.RequestId, identities); break; }
                    if (job.Status is JobStatus.Failed or JobStatus.Stopped or JobStatus.RecoveryNeeded)
                        throw new IOException(job.Error ?? "输入预查未完整结束，请使用正式扫描。");
                    await Task.Delay(20, token).ConfigureAwait(false);
                }
            }
            catch (Exception error) { failure = error; }
            // Shutdown cancels and drains real source reads and cleanup even
            // when the caller disconnected or the visible job already finished.
            try { await coordinator.ShutdownAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { failure = failure is null ? cleanup : new AggregateException("输入预查及资源排空均失败。", failure, cleanup); }
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            token.ThrowIfCancellationRequested();
            if (!Current()) throw new IOException("索引选择或代次已经变化，旧预查结果未发布。");
            BodyIndexQueryContract.Validate(result!);
            return result!;
            bool Current()
            {
                var current = selected();
                return current.Length == identities.Length && identities.All(item => stillSelected(item.IndexId, item.GenerationId) &&
                    current.Any(value => value.Definition.Id == item.IndexId && value.Generation.GenerationId == item.GenerationId));
            }
        }
        finally { slot.Release(); }
    }

    private sealed class LimitedDiscovery(IFileDiscovery inner) : IFileDiscovery
    {
        public async IAsyncEnumerable<DiscoveredResource> EnumerateAsync(ScanRequest request, [EnumeratorCancellation] CancellationToken token)
        {
            var count = 0; long bytes = 0;
            await foreach (var source in inner.EnumerateAsync(request, token).WithCancellation(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (source is null || source.IsDirectory || source.ArchiveCandidate || source.MailCandidate ||
                    source.ArchiveMember is not null || source.MailAttachment is not null || source.ArchiveBatch is not null || source.MailBatch is not null)
                    throw new InvalidDataException("输入预查发现了不支持的来源，请使用正式扫描。");
                if (++count > BodyIndexQueryContract.MaximumSources || source.Size < 0 && source.Error is null)
                    throw new IOException("输入预查超过来源预算，请缩小范围或使用正式扫描。");
                var charge = source.Excluded ? 0 : Math.Max(0, source.Size);
                if (charge > BodyIndexQueryContract.MaximumSourceBytes - bytes)
                    throw new IOException("输入预查超过读取大小预算，请缩小范围或使用正式扫描。");
                bytes += charge;
                yield return source;
            }
        }
    }
}

