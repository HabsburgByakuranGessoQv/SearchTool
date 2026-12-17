using Search.Contracts;
using Search.Infrastructure.Indexing;

namespace Search.CoreHost;

// Commands only admit background work. A disconnected reply never cancels or
// repeats a build; callers keep its command identifier and inspect that receipt.
internal static class BodyIndexRpc
{
    internal static async Task<object> RunAsync(BodyIndexManager manager, RpcRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (request.Command)
        {
            case "bodyIndexRenew": return manager.StartRenewal(BodyIndexRenewalContract.Read(request.Payload), token);
            case "bodyIndexRenewalReceipt":
                return await manager.ReadRenewalReceiptAsync(BodyIndexRenewalContract.Read(request.Payload), token).ConfigureAwait(false);
            case "bodyIndexBuild": return manager.StartBuild(BodyIndexControlContract.ReadBuild(request.Payload), token);
            case "bodyIndexRefresh": return manager.StartRefresh(BodyIndexProtocol.CommandId(request.Payload), token);
            case "bodyIndexSelectMany": return manager.StartSelectMany(BodyIndexSelectionContract.Read(request.Payload), token);
            case "bodyIndexSelect":
            case "bodyIndexReconcile":
                var target = BodyIndexProtocol.TargetCommand(request.Payload);
                return request.Command == "bodyIndexSelect" ? manager.StartSelect(target.CommandId, target.IndexId, token)
                    : manager.StartReconcile(target.CommandId, target.IndexId, token);
            case "bodyIndexCancel": return manager.RequestCancel(BodyIndexProtocol.CommandId(request.Payload));
            case "bodyIndexCommand":
                var commandId = BodyIndexProtocol.CommandId(request.Payload);
                return new BodyIndexCommandLookup(commandId, manager.FindCommand(commandId));
            case "bodyIndexBuildReceipt":
                return await manager.ReadBuildReceiptAsync(BodyIndexControlContract.ReadBuild(request.Payload), token).ConfigureAwait(false);
            case "bodyIndexSnapshotImportReceipt":
                return await manager.ReadSnapshotImportReceiptAsync(BodyIndexSnapshotContract.ReadImport(request.Payload), token).ConfigureAwait(false);
            case "bodyIndexDefinition":
                return await manager.ReadDefinitionAsync(BodyIndexProtocol.IndexId(request.Payload), token).ConfigureAwait(false);
            case "bodyIndexDisable":
                BodyIndexProtocol.Empty(request.Payload); manager.Disable(); return manager.State;
            case "bodyIndexState":
                BodyIndexProtocol.Empty(request.Payload); return manager.State;
            default: throw new ArgumentException("不支持的正文索引操作。");
        }
    }
}

