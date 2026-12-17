using System.Runtime.ExceptionServices;
using System.Text.Json;
using Search.Application.Indexing;
using Search.Contracts;

namespace Search.Infrastructure.Indexing;

internal sealed partial class BodyIndexManager
{
    // Export obtains one authenticated immutable generation, then releases its
    // store lock. Later updates cannot change the bytes being copied.
    internal async Task<IndexGenerationPayload> ReadSnapshotSourceAsync(string indexId, string expectedGeneration, CancellationToken token)
    {
        RequireId(indexId); RequireId(expectedGeneration);
        lock (gate) if (closing || seriousFailure) throw new InvalidOperationException("索引模块当前不可读取快照。");
        var payload = await BodyIndexFileStore.OpenExisting(dataDirectory, indexId).ReadPayloadAsync(indexId, token).ConfigureAwait(false);
        if (payload is null || payload.Generation.GenerationId != expectedGeneration)
            throw new IOException("所选索引代次已经变化，请核对后重新另存。");
        token.ThrowIfCancellationRequested();
        return new(BodyIndexDefinitionContract.Copy(payload.Definition), payload.Generation);
    }

    internal BodyIndexOperationView StartSnapshotImport(BodyIndexSnapshotImport original, BodyIndexSnapshotContents snapshot,
        CancellationToken admission = default)
    {
        var command = BodyIndexSnapshotContract.Copy(original);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Summary.Sha256 != command.SnapshotSha256) throw new ArgumentException("快照摘要与导入请求不一致。");
        return Start(command.CommandId, command.IndexId, BodyIndexOperationKind.ImportSnapshot, SnapshotFingerprint(command),
            operation => ImportSnapshotAsync(operation, command, snapshot), admission);
    }

    // An upload is already active work: retain its command before accepting
    // bytes. Cancellation, exit and reconciliation see the same task through
    // parsing, validation, publication and actual cleanup.
    internal BodyIndexOperationView StartSnapshotUpload(BodyIndexSnapshotImport original,
        Func<CancellationToken, Task<BodyIndexSnapshotContents>> receive, out bool receiving, CancellationToken admission = default)
    {
        var command = BodyIndexSnapshotContract.Copy(original);
        ArgumentNullException.ThrowIfNull(receive);
        return Start(command.CommandId, command.IndexId, BodyIndexOperationKind.ImportSnapshot, SnapshotFingerprint(command),
            async operation =>
            {
                var contents = await receive(operation.Cancellation.Token).ConfigureAwait(false);
                await ImportSnapshotAsync(operation, command, contents).ConfigureAwait(false);
            }, admission, out receiving);
    }

    internal async Task<BodyIndexBuildReceipt> ReadSnapshotImportReceiptAsync(BodyIndexSnapshotImport original, CancellationToken token)
    {
        var command = BodyIndexSnapshotContract.Copy(original);
        var lookup = await BodyIndexFileStore.OpenExisting(dataDirectory, command.IndexId)
            .ReadPublicationAsync(command.CommandId, token).ConfigureAwait(false);
        if (lookup.Payload is not null && lookup.CommandFingerprint != SnapshotFingerprint(command))
            throw new IOException("保存回执与本次快照导入意图不同，未重试。");
        return new(command.CommandId, command.IndexId, lookup.Payload is not null ? BodyIndexReceiptState.Committed :
            lookup.Uncommitted ? BodyIndexReceiptState.Uncommitted : BodyIndexReceiptState.Unknown);
    }

    private async Task ImportSnapshotAsync(Operation operation, BodyIndexSnapshotImport command, BodyIndexSnapshotContents snapshot)
    {
        var token = operation.Cancellation.Token;
        var payload = snapshot.PrepareImport(command, DateTimeOffset.UtcNow, token);
        var existing = BodyIndexFileStore.OpenExisting(dataDirectory, command.IndexId);
        var lookup = await existing.ReadPublicationAsync(command.CommandId, token).ConfigureAwait(false);
        if (lookup.Uncommitted) throw new PublicationUncertainException(new IOException("同一导入留下未提交载荷，未重复发布。"));
        if (lookup.Payload is not null)
        {
            if (lookup.CommandFingerprint != operation.Fingerprint || !SameDefinition(lookup.Payload.Definition, payload.Definition))
                throw new ArgumentException("已有保存记录与快照导入意图不同。");
            var currentDisk = await existing.ReadSnapshotAsync(command.IndexId, token).ConfigureAwait(false);
            lock (gate)
            {
                entries[command.IndexId] = View(command.IndexId, currentDisk);
                operation.View = operation.View with { GenerationId = command.CommandId, Notice = "已核对原导入，没有重复写入或选用。" };
            }
            return;
        }
        // Import always creates a separate index. Even an uncommitted target
        // directory belongs to another operation and is never silently adopted.
        if ((await existing.ReadSnapshotAsync(command.IndexId, token).ConfigureAwait(false)).DirectoryExists)
            throw new IOException("导入目标已经存在，请使用新的索引标识；原内容已保留。");
        if (IndexStorageDirectory.ListIndexIds(dataDirectory, token).Length >= IndexStorageDirectory.MaximumIndexes)
            throw new IOException("本机索引数量已到上限，未覆盖已有索引。");
        var storage = new BodyIndexFileStore(dataDirectory, payload.Definition, commandFingerprint: operation.Fingerprint, requireEmpty: true);
        var lifecycle = new BodyIndexLifecycle(command.IndexId, storage);
        Exception? failure = null; var published = false;
        try
        {
            await lifecycle.LoadAsync(token).ConfigureAwait(false);
            if (lifecycle.Current is not null) throw new IOException("导入目标已有代次，未覆盖。");
            try { await lifecycle.UpdateAsync(_ => Task.FromResult(payload.Generation), token).ConfigureAwait(false); }
            catch (Exception error) when (lifecycle.State.RequiresRefresh) { throw new PublicationUncertainException(error); }
            published = true;
            var disk = await storage.ReadSnapshotAsync(command.IndexId, CancellationToken.None).ConfigureAwait(false);
            if (disk.Payload?.Generation.GenerationId != command.CommandId)
                throw new PublicationUncertainException(new IOException("导入后的当前代次需要重新核对。"));
            lock (gate)
            {
                entries[command.IndexId] = View(command.IndexId, disk); uncertain.Remove(command.IndexId);
                operation.View = operation.View with { GenerationId = command.CommandId,
                    Progress = new(payload.Generation.Sources.Entries.Count, 0,
                        payload.Generation.Sources.Entries.Count(row => row.Coverage == IndexBodyCoverage.NamesOnly),
                        payload.Generation.Sources.Entries.Count(row => row.Coverage != IndexBodyCoverage.NamesOnly),
                        payload.Generation.Sources.AccountedBytes),
                    Notice = "已另存为独立索引，尚未确认当前本机来源；更新后才能用于正文排除。原索引未改动，也未自动选用。" };
            }
        }
        catch (Exception error) { failure = published && !HasUncertainPublication(error) ? new PublicationUncertainException(error) : error; }
        try { await lifecycle.CloseAsync().ConfigureAwait(false); }
        catch (Exception cleanup)
        {
            failure = failure is null ? cleanup : new AggregateException("快照导入及关闭均失败。", failure, cleanup);
            if (published && !HasUncertainPublication(failure)) failure = new PublicationUncertainException(failure);
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static string SnapshotFingerprint(BodyIndexSnapshotImport command) =>
        Digest(JsonSerializer.SerializeToUtf8Bytes(new { purpose = "FileSearch.IndexSnapshotImport.v1", command }, Protocol.Json));
}

