using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Application.Indexing;
using Search.Contracts;
using Search.Infrastructure.Runtime;

namespace Search.Infrastructure.Indexing;

// Optional local index operations. Construction and State are I/O-free. Work
// starts only through an explicit command; ordinary scans remain independent.
internal sealed partial class BodyIndexManager
{
    private readonly object gate = new();
    private readonly string dataDirectory;
    private readonly BodyIndexBuilder builder;
    private readonly Dictionary<string, BodyIndexEntryView> entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Operation> commands = new(StringComparer.Ordinal);
    private readonly HashSet<string> uncertain = new(StringComparer.Ordinal);
    private BodyIndexSelection? selected;
    private long selectionRevision;
    private Operation? current;
    private bool closing, seriousFailure;
    private Task? closeTask;
    private string? notice;

    internal BodyIndexManager(string dataDirectory, BodyIndexBuilder builder)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) throw new ArgumentException("索引数据目录无效。");
        this.dataDirectory = dataDirectory; this.builder = builder ?? throw new ArgumentNullException(nameof(builder));
    }

    internal bool Enabled { get { lock (gate) return !closing && !seriousFailure && selected is not null; } }
    internal BodyIndexScanSnapshot? Selected
    {
        get { lock (gate) return closing || seriousFailure || selected is null ? null :
            new(BodyIndexDefinitionContract.Copy(selected.Primary.Definition), selected.Primary.Generation); }
    }
    internal BodyIndexScanSnapshot[] SelectedIndexes
    {
        get { lock (gate) return closing || seriousFailure ? [] : selected?.CopySnapshots() ?? []; }
    }
    internal bool CanUseSnapshot(string indexId, string generationId)
    {
        lock (gate) return !closing && !seriousFailure && selected?.Contains(indexId, generationId) == true;
    }
    internal BodyIndexStatus State
    {
        get
        {
            lock (gate) return new(!closing && !seriousFailure && selected is not null, selected?.Primary.Definition.Id,
                entries.Values.OrderBy(value => value.Name ?? value.Id, StringComparer.Ordinal).ToArray(),
                current is null ? null : Snapshot(current), closing, notice, !closing && !seriousFailure, selected?.Ids ?? []);
        }
    }

    internal BodyIndexOperationView StartBuild(BodyIndexBuildCommand original, CancellationToken admission = default)
    {
        var command = BodyIndexControlContract.Copy(original);
        var fingerprint = Digest(JsonSerializer.SerializeToUtf8Bytes(command, Protocol.Json));
        return Start(command.CommandId, command.Definition.Id, command.Kind, fingerprint,
            operation => BuildAsync(operation, command), admission);
    }
    internal BodyIndexOperationView StartRefresh(string commandId, CancellationToken admission = default) =>
        Start(commandId, null, BodyIndexOperationKind.Refresh, "refresh", RefreshAsync, admission);
    internal BodyIndexOperationView StartSelect(string commandId, string indexId, CancellationToken admission = default) =>
        Start(commandId, RequireId(indexId), BodyIndexOperationKind.Select, "select:" + indexId,
            operation => LoadAsync(operation, select: true), admission);
    internal BodyIndexOperationView StartReconcile(string commandId, string indexId, CancellationToken admission = default) =>
        Start(commandId, RequireId(indexId), BodyIndexOperationKind.Reconcile, "reconcile:" + indexId,
            operation => LoadAsync(operation, select: false), admission);

    internal void Disable()
    {
        lock (gate)
        {
            if (closing) throw new InvalidOperationException("索引模块正在关闭。");
            selected = null; selectionRevision++;
        }
    }

    internal BodyIndexOperationView? FindCommand(string commandId)
    {
        RequireId(commandId);
        lock (gate) return commands.TryGetValue(commandId, out var operation) ? Snapshot(operation) : null;
    }

    internal async Task<BodyIndexOperationView> WaitAsync(string commandId, CancellationToken token = default)
    {
        RequireId(commandId);
        Operation operation;
        lock (gate) operation = commands.GetValueOrDefault(commandId) ?? throw new ArgumentException("索引操作记录不存在。");
        await operation.Task!.WaitAsync(token).ConfigureAwait(false);
        Task? draining;
        lock (gate) draining = operation.Cancelling;
        if (draining is not null) await draining.WaitAsync(token).ConfigureAwait(false);
        lock (gate) return Snapshot(operation);
    }

    internal async Task<BodyIndexBuildReceipt> ReadBuildReceiptAsync(BodyIndexBuildCommand original, CancellationToken token)
    {
        var command = BodyIndexControlContract.Copy(original);
        var fingerprint = Digest(JsonSerializer.SerializeToUtf8Bytes(command, Protocol.Json));
        var lookup = await BodyIndexFileStore.OpenExisting(dataDirectory, command.Definition.Id)
            .ReadPublicationAsync(command.CommandId, token).ConfigureAwait(false);
        if (lookup.Payload is { } payload && (lookup.CommandFingerprint != fingerprint || !SameDefinition(payload.Definition, command.Definition)))
            throw new IOException("保存记录与本次命令不一致，未重新执行。");
        return new(command.CommandId, command.Definition.Id, lookup.Payload is not null ? BodyIndexReceiptState.Committed :
            lookup.Uncommitted ? BodyIndexReceiptState.Uncommitted : BodyIndexReceiptState.Unknown);
    }

    internal async Task<BodyIndexDefinition> ReadDefinitionAsync(string indexId, CancellationToken token)
    {
        RequireId(indexId);
        var payload = await BodyIndexFileStore.OpenExisting(dataDirectory, indexId).ReadPayloadAsync(indexId, token).ConfigureAwait(false);
        return payload is null ? throw new IOException("该索引尚无可核对的保存定义。") : BodyIndexDefinitionContract.Copy(payload.Definition);
    }

    internal BodyIndexOperationView RequestCancel(string commandId)
    {
        var draining = CancelAsync(commandId);
        _ = draining.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return FindCommand(commandId)!;
    }

    private static BodyIndexOperationView Snapshot(Operation operation) => operation.View with
    { ResourcesSettled = operation.Task is { IsCompleted: true } && operation.Cancelling is not { IsCompleted: false } };

    internal Task CancelAsync(string commandId)
    {
        RequireId(commandId);
        lock (gate)
        {
            var operation = commands.GetValueOrDefault(commandId) ?? throw new ArgumentException("索引操作记录不存在，请先核对状态。");
            if (operation.Cancelling is not null) return operation.Cancelling;
            if (operation.Task!.IsCompleted || operation.WorkFinished) return operation.Task;
            operation.View = operation.View with { Status = BodyIndexOperationStatus.Cancelling, Notice = "正在停止并等待本次工作释放资源。" };
            return operation.Cancelling ??= Task.Run(() => CancelAndDrainAsync(operation));
        }
    }

    internal Task CloseAsync()
    {
        lock (gate)
        {
            if (closeTask is not null) return closeTask;
            closing = true; selected = null; selectionRevision++;
            var active = current;
            return closeTask = active is null ? Task.CompletedTask :
                active.Cancelling ??= Task.Run(() => CancelAndDrainAsync(active));
        }
    }

    private BodyIndexOperationView Start(string commandId, string? indexId, BodyIndexOperationKind kind, string fingerprint,
        Func<Operation, Task> work, CancellationToken admission) => Start(commandId, indexId, kind, fingerprint, work, admission, out _);

    private BodyIndexOperationView Start(string commandId, string? indexId, BodyIndexOperationKind kind, string fingerprint,
        Func<Operation, Task> work, CancellationToken admission, out bool started)
    {
        started = false;
        RequireId(commandId); admission.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (commands.TryGetValue(commandId, out var previous))
            {
                if (previous.Fingerprint != fingerprint) throw new ArgumentException("同一索引操作标识不能用于不同请求。");
                return Snapshot(previous);
            }
            if (closing || seriousFailure) throw new InvalidOperationException("索引模块当前不能接受新操作，普通查找仍可独立使用。");
            if (current?.Task is { IsCompleted: false } || current?.Cancelling is { IsCompleted: false }) throw new InvalidOperationException("已有索引操作在进行，请先等待或取消。");
            if (indexId is not null && uncertain.Contains(indexId) && kind is BodyIndexOperationKind.Create or BodyIndexOperationKind.Update or BodyIndexOperationKind.Rebuild or BodyIndexOperationKind.ImportSnapshot or BodyIndexOperationKind.Renew)
                throw new InvalidOperationException("该索引上次发布结果尚未核对，请先核对保存状态。");
            if (commands.Count >= 32)
            {
                var oldest = commands.Values.Where(value => value.Task!.IsCompleted).OrderBy(value => value.View.StartedUtc).First();
                commands.Remove(oldest.View.CommandId);
            }
            admission.ThrowIfCancellationRequested();
            var operation = new Operation(new(commandId, indexId, kind, BodyIndexOperationStatus.Running, DateTimeOffset.UtcNow,
                null, null, null, null), fingerprint, selectionRevision);
            commands.Add(commandId, operation); current = operation; notice = null; started = true;
            operation.Task = Task.Run(() => ExecuteAsync(operation, work));
            return Snapshot(operation);
        }
    }

    private async Task ExecuteAsync(Operation operation, Func<Operation, Task> work)
    {
        try
        {
            await work(operation).ConfigureAwait(false);
            lock (gate) operation.View = operation.View with { Status = BodyIndexOperationStatus.Completed, FinishedUtc = DateTimeOffset.UtcNow };
        }
        catch (Exception error)
        {
            var inspected = ReaderFaultPolicy.ScanSessionFault(error);
            lock (gate)
            {
                operation.Failure = error;
                var unknown = HasUncertainPublication(error);
                var canceled = error is OperationCanceledException { InnerException: null } && operation.Cancellation.IsCancellationRequested;
                operation.View = operation.View with
                {
                    Status = unknown ? BodyIndexOperationStatus.NeedsReconcile : canceled ? BodyIndexOperationStatus.Cancelled : BodyIndexOperationStatus.Failed,
                    FinishedUtc = DateTimeOffset.UtcNow,
                    Notice = unknown ? "发布结果需要只读核对，未自动重试，也未假定旧代次仍是当前。" :
                        canceled ? "本次索引操作已停止；未确认文件仍保留。" : "索引操作未完成，原文件已保留。 " + FailureMessage(error)
                };
                if (unknown && operation.View.IndexId is { } id)
                {
                    uncertain.Add(id);
                    if (selected?.Contains(id) == true) { selected = selected.Retain(item => item.Definition.Id != id); selectionRevision++; }
                }
                if (inspected.Fatal is not null || inspected.Incomplete || HasUnsettledResources(error))
                { seriousFailure = true; selected = null; notice = "索引资源故障，模块已停止接受新操作。"; }
            }
        }
        finally
        {
            // State has a terminal outcome before its task actually finishes.
            // New work checks Task completion, not only the visible state.
            var dispose = false;
            lock (gate)
            {
                operation.WorkFinished = true;
                if (operation.CancellationRequest is null && !operation.CancellationDisposed)
                { operation.CancellationDisposed = true; dispose = true; }
            }
            if (dispose) operation.Cancellation.Dispose();
        }
    }

    private async Task BuildAsync(Operation operation, BodyIndexBuildCommand command)
    {
        var token = operation.Cancellation.Token;
        var id = command.Definition.Id;
        var existing = BodyIndexFileStore.OpenExisting(dataDirectory, id);
        var lookup = await existing.ReadPublicationAsync(command.CommandId, token).ConfigureAwait(false);
        if (lookup.Uncommitted) throw new PublicationUncertainException(new IOException("同一操作留下未提交载荷，未重复构建。"));
        var receipt = lookup.Payload;
        if (receipt is not null)
        {
            if (lookup.CommandFingerprint != operation.Fingerprint || !SameDefinition(receipt.Definition, command.Definition)) throw new ArgumentException("已有提交与本次命令定义不同，未重复执行。");
            var currentDisk = await existing.ReadSnapshotAsync(id, token).ConfigureAwait(false);
            lock (gate)
            {
                entries[id] = View(id, currentDisk);
                operation.View = operation.View with { GenerationId = command.CommandId, Notice = "已核对该次保存记录，没有重复构建或发布。" };
                if (currentDisk.Payload?.Generation.GenerationId == command.CommandId)
                    Adopt(operation, command, currentDisk.Payload);
            }
            return;
        }
        if (command.Kind == BodyIndexOperationKind.Create &&
            IndexStorageDirectory.ListIndexIds(dataDirectory, token).Length >= IndexStorageDirectory.MaximumIndexes)
            throw new IOException("本机索引数量已到上限，已有数据未改动。");
        var storage = new BodyIndexFileStore(dataDirectory, command.Definition, commandFingerprint: operation.Fingerprint);
        var lifecycle = new BodyIndexLifecycle(id, storage);
        Exception? failure = null;
        var publicationConfirmed = false;
        try
        {
            await lifecycle.LoadAsync(token).ConfigureAwait(false);
            if (lifecycle.Current?.GenerationId != command.ExpectedGenerationId)
                throw new IOException("索引当前代次已变化，未重新构建或覆盖。");
            try
            {
                await lifecycle.UpdateAsync(cancellation => builder.BuildAsync(command.Definition, command.CommandId, cancellation, value =>
                {
                    lock (gate) operation.View = operation.View with { Progress = new(value.Sources, value.CompleteBodies, value.NameOnly, value.Uncovered, value.AccountedBytes) };
                }), token).ConfigureAwait(false);
            }
            catch (Exception error) when (lifecycle.State.RequiresRefresh)
            { throw new PublicationUncertainException(error); }
            publicationConfirmed = true;
            var confirmed = lifecycle.Current ?? throw new PublicationUncertainException(new IOException("提交后代次无法确认。"));
            // A known commit remains known even if cancellation arrives now.
            var disk = await storage.ReadSnapshotAsync(id, CancellationToken.None).ConfigureAwait(false);
            if (disk.Payload?.Generation.GenerationId != confirmed.GenerationId)
                throw new PublicationUncertainException(new IOException("保存后当前代次已变化。"));
            lock (gate)
            {
                entries[id] = View(id, disk); uncertain.Remove(id);
                operation.View = operation.View with { GenerationId = confirmed.GenerationId };
                Adopt(operation, command, disk.Payload);
            }
        }
        catch (Exception error) { failure = publicationConfirmed && !HasUncertainPublication(error) ? new PublicationUncertainException(error) : error; }
        try { await lifecycle.CloseAsync().ConfigureAwait(false); }
        catch (Exception cleanup)
        {
            failure = failure is null ? cleanup : new AggregateException("索引操作及关闭均失败。", failure, cleanup);
            if (publicationConfirmed && !HasUncertainPublication(failure)) failure = new PublicationUncertainException(failure);
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private void Adopt(Operation operation, BodyIndexBuildCommand command, IndexGenerationPayload payload)
    {
        if (!closing && !seriousFailure && operation.SelectionRevision == selectionRevision &&
            (command.SelectOnComplete || selected?.Contains(command.Definition.Id) == true))
            AdoptSelected(operation, payload, command.SelectOnComplete);
    }

    private async Task LoadAsync(Operation operation, bool select)
    {
        var id = operation.View.IndexId!;
        var disk = await BodyIndexFileStore.OpenExisting(dataDirectory, id).ReadSnapshotAsync(id, operation.Cancellation.Token).ConfigureAwait(false);
        operation.Cancellation.Token.ThrowIfCancellationRequested();
        if (select && disk.Payload is null) throw new IOException("该索引尚无已提交代次，未替换当前选择。");
        lock (gate)
        {
            entries[id] = View(id, disk); uncertain.Remove(id);
            operation.View = operation.View with { GenerationId = disk.Payload?.Generation.GenerationId };
            if (!closing && !seriousFailure && operation.SelectionRevision == selectionRevision && (select || selected?.Contains(id) == true))
            {
                if (disk.Payload is { } payload) AdoptSelected(operation, payload, select);
                else { selected = selected?.Retain(item => item.Definition.Id != id); selectionRevision++; }
            }
        }
    }

    private async Task RefreshAsync(Operation operation)
    {
        var token = operation.Cancellation.Token;
        var ids = IndexStorageDirectory.ListIndexIds(dataDirectory, token);
        var refreshed = new Dictionary<string, BodyIndexEntryView>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var disk = await BodyIndexFileStore.OpenExisting(dataDirectory, id).ReadSnapshotAsync(id, token).ConfigureAwait(false);
                refreshed.Add(id, View(id, disk));
            }
            catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
            {
                var inspected = ReaderFaultPolicy.ScanSessionFault(error);
                if (inspected.Fatal is not null || inspected.Incomplete || HasUnsettledResources(error)) throw;
                token.ThrowIfCancellationRequested();
                refreshed.Add(id, new(id, null, null, null, null, null, null, null, null, null, null, null,
                    DateTimeOffset.UtcNow, "保存内容暂时无法核对，原文件已保留。"));
            }
        }
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            entries.Clear();
            foreach (var pair in refreshed) entries.Add(pair.Key, pair.Value);
            if (selected is { } previous)
            {
                var retained = previous.Retain(item => entries.TryGetValue(item.Definition.Id, out var entry) &&
                    entry.GenerationId == item.Generation.GenerationId);
                if (retained?.Snapshots.Count != previous.Snapshots.Count)
                { selected = retained; selectionRevision++; notice = "部分所选索引状态已变化，已停用该部分；其余选择与原文件保留。"; }
            }
        }
    }

    private static BodyIndexEntryView View(string id, BodyIndexStoredSnapshot disk)
    {
        var generation = disk.Payload?.Generation;
        var rows = generation?.Sources.Entries;
        return new(id, disk.Payload?.Definition.Name, generation?.GenerationId, generation?.CreatedUtc, rows?.Count,
            rows?.Count(value => value.Coverage == IndexBodyCoverage.Complete),
            rows?.Count(value => value.Coverage == IndexBodyCoverage.NamesOnly),
            rows?.Count(value => value.Coverage is IndexBodyCoverage.Partial or IndexBodyCoverage.Unavailable),
            disk.Commits, disk.OrphanedFiles, disk.StoredBytes, disk.CapacityBytes, DateTimeOffset.UtcNow,
            disk.OrphanedFiles > 0 ? "存在未提交或遗留暂存文件，已保留；它们不是当前索引代次。" :
                generation is null ? "尚无已提交代次。" : null);
    }

    private async Task CancelAndDrainAsync(Operation operation)
    {
        Exception? failure = null;
        Task? request;
        lock (gate)
        {
            if (!operation.WorkFinished && !operation.CancellationDisposed)
                operation.CancellationRequest ??= Task.Run(async () => await operation.Cancellation.CancelAsync().ConfigureAwait(false));
            request = operation.CancellationRequest;
        }
        try { if (request is not null) await request.ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        try { await operation.Task!.ConfigureAwait(false); }
        catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        var dispose = false;
        lock (gate) { if (!operation.CancellationDisposed) { operation.CancellationDisposed = true; dispose = true; } }
        if (dispose) operation.Cancellation.Dispose();
        var stored = operation.Failure;
        if (stored is not null)
        {
            var inspected = ReaderFaultPolicy.ScanSessionFault(stored);
            if (inspected.Fatal is not null || inspected.Incomplete || HasUnsettledResources(stored))
                failure = failure is null ? stored : new AggregateException(failure, stored);
        }
        if (failure is not null)
        {
            lock (gate)
            {
                operation.Failure = failure; seriousFailure = true; selected = null; selectionRevision++;
                operation.View = operation.View with { Status = HasUncertainPublication(failure) ?
                    BodyIndexOperationStatus.NeedsReconcile : BodyIndexOperationStatus.Failed,
                    Notice = "取消或资源关闭发生故障，原数据保留；索引模块已停止接受新操作。" };
                notice = operation.View.Notice;
            }
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
    private static bool HasUnsettledResources(Exception error)
    {
        var pending = new Stack<Exception>(); var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Push(error);
        while (pending.TryPop(out var current))
        {
            if (!seen.Add(current)) continue;
            if (seen.Count > 64 || current is AggregateException || current.Data.Contains("ReadCleanupFailure")) return true;
            if (current.InnerException is { } inner) pending.Push(inner);
        }
        return false;
    }

    private static bool HasUncertainPublication(Exception error)
    {
        var pending = new Stack<Exception>(); var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Push(error);
        while (pending.TryPop(out var current))
        {
            if (!seen.Add(current)) continue;
            if (seen.Count > 64 || current is PublicationUncertainException) return true;
            if (current is AggregateException aggregate)
            {
                foreach (var child in aggregate.InnerExceptions)
                { if (pending.Count + seen.Count >= 64) return true; pending.Push(child); }
            }
            else if (current.InnerException is { } inner) pending.Push(inner);
        }
        return false;
    }
    private static string FailureMessage(Exception error)
    {
        var value = error.Message;
        if (!PreviewLayoutContract.WellFormed(value)) return "请核对来源、范围及保存位置。";
        var length = Math.Min(value.Length, 240);
        if (length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
        return new string(value.AsSpan(0, length).ToArray().Select(character => char.IsControl(character) ? ' ' : character).ToArray());
    }
    private static string RequireId(string value) => BodyIndexDefinitionContract.Id(value) ? value : throw new ArgumentException("索引或操作标识无效。");
    private static bool SameDefinition(BodyIndexDefinition left, BodyIndexDefinition right) =>
        JsonSerializer.SerializeToUtf8Bytes(left, Protocol.Json).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right, Protocol.Json));
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private sealed class PublicationUncertainException(Exception inner) : IOException("索引发布结果需要核对。", inner);
    private sealed class Operation(BodyIndexOperationView view, string fingerprint, long selectionRevision)
    {
        internal BodyIndexOperationView View = view;
        internal readonly string Fingerprint = fingerprint;
        internal readonly long SelectionRevision = selectionRevision;
        internal readonly CancellationTokenSource Cancellation = new();
        internal Task? Task, Cancelling, CancellationRequest;
        internal bool WorkFinished, CancellationDisposed;
        internal Exception? Failure;
    }
}
