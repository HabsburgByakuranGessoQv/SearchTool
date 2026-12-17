using System.Text.Json;
using Search.Application.Indexing;
using Search.Contracts;

namespace Search.Infrastructure.Indexing;

internal sealed partial class BodyIndexManager
{
    internal BodyIndexOperationView StartSelectMany(BodyIndexSelectionCommand original, CancellationToken admission = default)
    {
        var command = BodyIndexSelectionContract.Copy(original);
        var fingerprint = "select-many:" + Digest(JsonSerializer.SerializeToUtf8Bytes(command, Protocol.Json));
        return Start(command.CommandId, null, BodyIndexOperationKind.SelectMany, fingerprint,
            operation => SelectManyAsync(operation, command), admission);
    }

    private async Task SelectManyAsync(Operation operation, BodyIndexSelectionCommand command)
    {
        var token = operation.Cancellation.Token;
        var snapshots = new List<BodyIndexScanSnapshot>();
        var refreshed = new List<BodyIndexEntryView>();
        BodyIndexSelection? next = null;
        foreach (var id in command.IndexIds)
        {
            token.ThrowIfCancellationRequested();
            var disk = await BodyIndexFileStore.OpenExisting(dataDirectory, id).ReadSnapshotAsync(id, token).ConfigureAwait(false);
            if (disk.Payload is not { } payload) throw new IOException("所选组合包含尚无已提交代次的索引，原选择未改动。");
            snapshots.Add(new(BodyIndexDefinitionContract.Copy(payload.Definition), payload.Generation));
            // Check the cumulative budget after each read, before loading another.
            next = BodyIndexSelection.Create(snapshots);
            refreshed.Add(View(id, disk));
        }
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            foreach (var entry in refreshed) { entries[entry.Id] = entry; uncertain.Remove(entry.Id); }
            if (!closing && !seriousFailure && operation.SelectionRevision == selectionRevision)
            {
                selected = next; selectionRevision++;
                operation.View = operation.View with { Notice = $"本次已选用 {command.IndexIds.Length} 个索引；查找范围仍由当前查找条件决定。" };
            }
            else operation.View = operation.View with { Notice = "组合已核对，但选择随后已被停用或改变，没有重新启用。" };
        }
    }

    // Called under gate after a confirmed publication/read. A capacity failure
    // changes only in-memory selection and must not turn a known commit unknown.
    private void AdoptSelected(Operation operation, IndexGenerationPayload payload, bool single)
    {
        var replacement = new BodyIndexScanSnapshot(BodyIndexDefinitionContract.Copy(payload.Definition), payload.Generation);
        try { selected = single ? BodyIndexSelection.Create([replacement]) : selected!.Replace(replacement); }
        catch (IndexSelectionLimitException)
        {
            selected = selected?.Retain(item => item.Definition.Id != payload.Definition.Id);
            operation.View = operation.View with { Notice = "保存代次已确认，但更新后组合超过容量；已停用该索引加速，其余选择及全部文件保留。" };
        }
        selectionRevision++;
    }
}

