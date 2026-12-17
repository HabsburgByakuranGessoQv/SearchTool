namespace Search.Application.Indexing;

internal sealed class BodyIndexGeneration
{
    internal BodyIndexGeneration(string indexId, string generationId, string definitionHash,
        DateTimeOffset createdUtc, IndexSourceCatalog sources, IndexCandidateBudget? budget = null, CancellationToken token = default)
    {
        if (!CanonicalId(indexId) || !CanonicalId(generationId) || definitionHash is not { Length: 64 } ||
            !definitionHash.All(value => value is >= '0' and <= '9' or >= 'A' and <= 'F') ||
            createdUtc.Offset != TimeSpan.Zero || createdUtc == DateTimeOffset.MinValue)
            throw new ArgumentException("索引代次身份无效。");
        IndexId = indexId; GenerationId = generationId; DefinitionHash = definitionHash; CreatedUtc = createdUtc;
        Sources = sources ?? throw new ArgumentNullException(nameof(sources));
        // Derive postings from this exact immutable catalog, never accept a
        // separate table whose missing terms could invent negative evidence.
        Candidates = Sources.BuildCandidates(budget ?? new(), token);
    }
    internal string IndexId { get; }
    internal string GenerationId { get; }
    internal string DefinitionHash { get; }
    internal DateTimeOffset CreatedUtc { get; }
    internal IndexCandidateTable Candidates { get; }
    internal IndexSourceCatalog Sources { get; }
    internal static bool CanonicalId(string value) =>
        Search.Contracts.BodyIndexDefinitionContract.Id(value);
}

internal enum IndexPublicationResult { Published, Conflict }
internal enum IndexOperationPhase { Idle, Loading, Building, Publishing, Closing }
internal enum IndexOperationIssue { None, ReadFailed, BuildFailed, PublicationUncertain, ConcurrentChange }

// Each storage implementation must publish atomically against expectedGeneration.
// Published means the new generation is durably committed. Conflict means this
// candidate was not published. A thrown publication has an unknown outcome and
// requires a fresh verified read before any further write, never an automatic retry.
internal interface IBodyIndexGenerationStore
{
    Task<BodyIndexGeneration?> ReadCurrentAsync(string indexId, CancellationToken token);
    Task<IndexPublicationResult> PublishAsync(BodyIndexGeneration candidate, string? expectedGeneration, CancellationToken token);
}

internal sealed record BodyIndexLifecycleState(bool Initialized, IndexOperationPhase Phase, IndexOperationIssue Issue,
    bool RequiresRefresh, string? CurrentGeneration, string? LastConfirmedGeneration);

// One optional index, independent of result storage, readers and global settings.
// Building retains the last verified immutable generation. Actual source
// freshness and final matching remain separate preconditions at the query edge.
internal sealed class BodyIndexLifecycle
{
    private readonly string indexId;
    private readonly IBodyIndexGenerationStore store;
    private readonly object gate = new();
    private BodyIndexGeneration? current;
    private bool initialized, requiresRefresh, closing;
    private IndexOperationPhase phase;
    private IndexOperationIssue issue;
    private CancellationTokenSource? operationCancellation;
    private CancellationToken operationToken;
    private Task? operation, canceling, closeTask;

    internal BodyIndexLifecycle(string indexId, IBodyIndexGenerationStore store)
    {
        if (!BodyIndexGeneration.CanonicalId(indexId)) throw new ArgumentException("索引标识无效。");
        this.indexId = indexId; this.store = store ?? throw new ArgumentNullException(nameof(store));
    }

    internal BodyIndexGeneration? Current
    { get { lock (gate) return initialized && !requiresRefresh && !closing ? current : null; } }

    internal BodyIndexLifecycleState State
    {
        get
        {
            lock (gate) return new(initialized, closing ? IndexOperationPhase.Closing : phase, issue, requiresRefresh,
                initialized && !requiresRefresh && !closing ? current?.GenerationId : null, current?.GenerationId);
        }
    }

    internal Task LoadAsync(CancellationToken token) => Start(IndexOperationPhase.Loading, async cancellation =>
    {
        try
        {
            var loaded = await store.ReadCurrentAsync(indexId, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (loaded is not null && loaded.IndexId != indexId) throw new InvalidDataException("索引存储返回了不同身份。");
            lock (gate) { current = loaded; initialized = true; requiresRefresh = false; issue = IndexOperationIssue.None; }
        }
        catch (OperationCanceledException error) when (cancellation.IsCancellationRequested && error.InnerException is null) { throw; }
        catch
        {
            lock (gate) { requiresRefresh = true; issue = IndexOperationIssue.ReadFailed; }
            throw;
        }
    }, token, needsCurrent: false);

    internal Task UpdateAsync(Func<CancellationToken, Task<BodyIndexGeneration>> build, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(build);
        return Start(IndexOperationPhase.Building, async cancellation =>
        {
            string? expected;
            lock (gate) expected = current?.GenerationId;
            var publishing = false;
            try
            {
                var candidate = await build(cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (candidate is null || candidate.IndexId != indexId || candidate.GenerationId == expected)
                    throw new InvalidDataException("新索引代次的身份不符合本次更新。");
                lock (gate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    phase = IndexOperationPhase.Publishing;
                }
                publishing = true;
                var result = await store.PublishAsync(candidate, expected, cancellation).ConfigureAwait(false);
                if (!Enum.IsDefined(result)) throw new InvalidDataException("索引发布结果无法确认。");
                lock (gate)
                {
                    if (result == IndexPublicationResult.Published)
                    {
                        // A known commit is not undone or reported as canceled
                        // just because cancellation arrived with its reply.
                        current = candidate; requiresRefresh = false; issue = IndexOperationIssue.None;
                    }
                    else { requiresRefresh = true; issue = IndexOperationIssue.ConcurrentChange; }
                }
            }
            catch (OperationCanceledException error) when (!publishing && cancellation.IsCancellationRequested && error.InnerException is null) { throw; }
            catch
            {
                lock (gate)
                {
                    if (publishing) { requiresRefresh = true; issue = IndexOperationIssue.PublicationUncertain; }
                    else issue = IndexOperationIssue.BuildFailed;
                }
                throw;
            }
        }, token, needsCurrent: true);
    }

    internal Task CancelActiveAsync()
    {
        lock (gate)
        {
            if (canceling is not null) return canceling;
            if (operation is null || operation.IsCompleted) return Task.CompletedTask;
            var active = operation; var cancellation = operationCancellation!; var token = operationToken;
            return canceling = Task.Run(() => CancelAndDrainAsync(active, cancellation, token));
        }
    }

    internal Task CloseAsync()
    {
        lock (gate)
        {
            if (closeTask is not null) return closeTask;
            closing = true;
            if (canceling is not null) return closeTask = canceling;
            var active = operation; var cancellation = operationCancellation; var token = operationToken;
            return closeTask = active is null || active.IsCompleted ? Task.CompletedTask :
                Task.Run(() => CancelAndDrainAsync(active, cancellation!, token));
        }
    }

    private Task Start(IndexOperationPhase selected, Func<CancellationToken, Task> action, CancellationToken token, bool needsCurrent)
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (closing) throw new IOException("索引正在关闭。");
            if (operation is { IsCompleted: false } || canceling is { IsCompleted: false })
                throw new InvalidOperationException("这个索引已有操作正在进行。");
            if (needsCurrent && (!initialized || requiresRefresh))
                throw new InvalidOperationException("请先刷新并确认索引当前代次，再更新。");
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            operationCancellation = cancellation; operationToken = cancellation.Token;
            phase = selected; issue = IndexOperationIssue.None; canceling = null;
            return operation = Task.Run(async () =>
            {
                try { await action(cancellation.Token).ConfigureAwait(false); }
                finally
                {
                    try { cancellation.Dispose(); }
                    finally { lock (gate) phase = IndexOperationPhase.Idle; }
                    // Keep the task reference until it really completes; a
                    // concurrent close must also await this final cleanup.
                }
            });
        }
    }

    private static async Task CancelAndDrainAsync(Task active, CancellationTokenSource cancellation, CancellationToken token)
    {
        Exception? failure = null;
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { } // Only this operation owns/disposes the source; still await its task.
        catch (Exception error) { failure = error; }
        try { await active.ConfigureAwait(false); }
        catch (OperationCanceledException error) when (token.IsCancellationRequested && error.InnerException is null) { }
        catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

