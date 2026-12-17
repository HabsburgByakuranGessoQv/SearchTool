using System.Text.Json;
using Search.Application;
using Search.Contracts;

namespace Search.CoreHost;

internal static class ResultAnnotationRpc
{
    internal static object PageWithSources(ResultPage page, CancellationToken token)
    {
        var sources = new string[page.Items.Length];
        for (var index = 0; index < sources.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            sources[index] = ResultAnnotationContract.SourceIdentity(page.Items[index]);
        }
        return new { page, sources };
    }

    // A read-only receipt lookup verifies the original intent with the same
    // canonical encoding that the writer stored, including the exact note.
    internal static ResultAnnotationReceiptLookup Confirm(IResultAnnotationStore store, JsonElement payload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (payload.TryGetProperty("originalCommandId", out _))
        {
            var undo = ResultAnnotationProtocol.ReadUndo(payload);
            var prior = store.GetAnnotationReceipt(undo.CommandId, token);
            if (prior is null) return new(undo.CommandId, null);
            var original = store.GetAnnotationReceipt(undo.OriginalCommandId, token)
                ?? throw new InvalidDataException("缺少撤销所对应的原标记回执。");
            return new(undo.CommandId, ResultAnnotationProtocol.ValidateUndone(prior, undo, original));
        }

        var mutation = ResultAnnotationProtocol.ReadMutation(payload);
        var receipt = store.GetAnnotationReceipt(mutation.CommandId, token);
        return new(mutation.CommandId, receipt is null ? null : ResultAnnotationProtocol.ValidateApplied(receipt, mutation));
    }

    internal static object Run(IResultAnnotationStore store, RpcRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (request.Command)
        {
            case "resultAnnotationsRead":
                var selection = ResultAnnotationProtocol.ReadSelection(request.Payload);
                return ResultAnnotationContract.Copy(store.ReadAnnotations(selection, token), selection);
            case "resultAnnotationsReceipt":
                var commandId = ResultAnnotationProtocol.ReadReceiptRequest(request.Payload);
                var receipt = store.GetAnnotationReceipt(commandId, token);
                if (receipt is not null && receipt.CommandId != commandId) throw new InvalidDataException("标记回执身份不一致。");
                return new ResultAnnotationReceiptLookup(commandId, receipt is null ? null : ResultAnnotationContract.Copy(receipt));
            case "resultAnnotationsApply":
                var mutation = ResultAnnotationProtocol.ReadMutation(request.Payload);
                return ResultAnnotationProtocol.ValidateApplied(store.ApplyAnnotations(mutation, token), mutation);
            case "resultAnnotationsUndo":
                var undo = ResultAnnotationProtocol.ReadUndo(request.Payload);
                return ResultAnnotationProtocol.ValidateUndone(store.UndoAnnotations(undo, token), undo);
            default:
                throw new ArgumentException("不支持的标记操作。");
        }
    }
}

