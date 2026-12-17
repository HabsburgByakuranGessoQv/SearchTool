using System.Runtime.ExceptionServices;
using System.Text.Json;
using Search.Application.Indexing;
using Search.Contracts;

namespace Search.Infrastructure.Indexing;

internal sealed partial class BodyIndexManager
{
    internal BodyIndexOperationView StartRenewal(BodyIndexRenewalCommand original, CancellationToken admission = default)
    {
        var command = BodyIndexRenewalContract.Copy(original);
        return Start(command.CommandId, command.IndexId, BodyIndexOperationKind.Renew, RenewalFingerprint(command),
            operation => RenewAsync(operation, command), admission);
    }

    internal async Task<BodyIndexBuildReceipt> ReadRenewalReceiptAsync(BodyIndexRenewalCommand original, CancellationToken token)
    {
        var command = BodyIndexRenewalContract.Copy(original);
        var lookup = await BodyIndexFileStore.OpenExisting(dataDirectory, command.IndexId)
            .ReadPublicationAsync(command.CommandId, token).ConfigureAwait(false);
        if (lookup.Payload is not null && lookup.CommandFingerprint != RenewalFingerprint(command))
            throw new IOException("保存回执与本次索引整理意图不同，未重试。");
        return new(command.CommandId, command.IndexId, lookup.Payload is not null ? BodyIndexReceiptState.Committed :
            lookup.Uncommitted ? BodyIndexReceiptState.Uncommitted : BodyIndexReceiptState.Unknown);
    }

    private async Task RenewAsync(Operation operation, BodyIndexRenewalCommand command)
    {
        var token = operation.Cancellation.Token;
        var existing = BodyIndexFileStore.OpenExisting(dataDirectory, command.IndexId);
        var lookup = await existing.ReadPublicationAsync(command.CommandId, token).ConfigureAwait(false);
        if (lookup.Uncommitted) throw new PublicationUncertainException(new IOException("本次整理留下未提交载荷，未重复写入。"));
        if (lookup.Payload is not null)
        {
            if (lookup.CommandFingerprint != operation.Fingerprint) throw new ArgumentException("已有记录与本次整理意图不同。");
            var currentDisk = await existing.ReadSnapshotAsync(command.IndexId, token).ConfigureAwait(false);
            lock (gate)
            {
                entries[command.IndexId] = View(command.IndexId, currentDisk);
                operation.View = operation.View with { GenerationId = command.CommandId, Notice = "已核对原整理记录，没有再次复制或改变选用。" };
            }
            return;
        }
        if ((await existing.ReadSnapshotAsync(command.IndexId, token).ConfigureAwait(false)).DirectoryExists)
            throw new IOException("整理目标已有目录，未借用、覆盖或清理。");
        if (IndexStorageDirectory.ListIndexIds(dataDirectory, token).Length >= IndexStorageDirectory.MaximumIndexes)
            throw new IOException("本机索引已到 32 个目录上限；整理需要一个新的目录名额，原数据未改动。");
        var source = await BodyIndexFileStore.OpenExisting(dataDirectory, command.SourceIndexId)
            .ReadSnapshotAsync(command.SourceIndexId, token).ConfigureAwait(false);
        if (source.Payload is not { } original || original.Generation.GenerationId != command.SourceGenerationId)
            throw new IOException("原索引代次已变化或尚未确认，请刷新后重新选择，未创建整理副本。");
        var definition = BodyIndexDefinitionContract.Copy(original.Definition with { Id = command.IndexId, Name = command.Name });
        // This is an authenticated local copy, not an imported external claim.
        // Original freshness facts remain unchanged; queries still verify them.
        var generation = new BodyIndexGeneration(command.IndexId, command.CommandId, original.Generation.DefinitionHash,
            DateTimeOffset.UtcNow, original.Generation.Sources);
        token.ThrowIfCancellationRequested();
        var storage = new BodyIndexFileStore(dataDirectory, definition, commandFingerprint: operation.Fingerprint, requireEmpty: true);
        var lifecycle = new BodyIndexLifecycle(command.IndexId, storage);
        Exception? failure = null; var published = false;
        try
        {
            await lifecycle.LoadAsync(token).ConfigureAwait(false);
            if (lifecycle.Current is not null) throw new IOException("整理目标已有代次，未覆盖。");
            try { await lifecycle.UpdateAsync(_ => Task.FromResult(generation), token).ConfigureAwait(false); }
            catch (Exception error) when (lifecycle.State.RequiresRefresh) { throw new PublicationUncertainException(error); }
            published = true;
            var disk = await storage.ReadSnapshotAsync(command.IndexId, CancellationToken.None).ConfigureAwait(false);
            if (disk.Payload?.Generation.GenerationId != command.CommandId)
                throw new PublicationUncertainException(new IOException("整理副本的提交后状态需要核对。"));
            lock (gate)
            {
                entries[command.SourceIndexId] = View(command.SourceIndexId, source);
                entries[command.IndexId] = View(command.IndexId, disk); uncertain.Remove(command.IndexId);
                operation.View = operation.View with { GenerationId = command.CommandId,
                    Progress = new(generation.Sources.Entries.Count,
                        generation.Sources.Entries.Count(row => row.Coverage == IndexBodyCoverage.Complete),
                        generation.Sources.Entries.Count(row => row.Coverage == IndexBodyCoverage.NamesOnly),
                        generation.Sources.Entries.Count(row => row.Coverage is IndexBodyCoverage.Partial or IndexBodyCoverage.Unavailable),
                        generation.Sources.AccountedBytes),
                    Notice = "已整理为只含所选代次的新索引，尚未选用。旧提交、未确认文件及原选择全部保留；这不会释放原目录空间，也未重新核对来源。" };
            }
        }
        catch (Exception error) { failure = published && !HasUncertainPublication(error) ? new PublicationUncertainException(error) : error; }
        try { await lifecycle.CloseAsync().ConfigureAwait(false); }
        catch (Exception cleanup)
        {
            failure = failure is null ? cleanup : new AggregateException("索引整理及关闭均失败。", failure, cleanup);
            if (published && !HasUncertainPublication(failure)) failure = new PublicationUncertainException(failure);
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
    private static string RenewalFingerprint(BodyIndexRenewalCommand command) =>
        Digest(JsonSerializer.SerializeToUtf8Bytes(new { purpose = "FileSearch.IndexRenewal.v1", command }, Protocol.Json));
}

