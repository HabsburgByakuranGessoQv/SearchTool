using System.Text.Json;
using Search.Contracts;
using Search.Infrastructure.Indexing;

namespace Search.CoreHost;

// Only this module understands snapshot uploads. Shared RPC code supplies
// bounded read admission, progress, framing and actual shutdown drainage.
internal sealed class BodyIndexSnapshotRpcSession(BodyIndexManager manager,
    Func<Func<BodyIndexOperationView>, BodyIndexOperationView> admit)
{
    internal async Task<object> RunAsync(RpcRequest request, Stream pipe,
        Func<RpcResponse, CancellationToken, Task> send, Action progress, CancellationToken token)
    {
        if (request.Command == "bodyIndexSnapshotCopy")
        {
            var selection = BodyIndexSnapshotProtocol.Read<BodyIndexSnapshotCopy>(request.Payload);
            BodyIndexSnapshotProtocol.Validate(selection);
            var snapshot = await manager.ReadSnapshotSourceAsync(selection.IndexId, selection.GenerationId, token).ConfigureAwait(false);
            using var output = new ArchiveTransferStream(request.RequestId, async (frame, cancellation) =>
            {
                await send(frame, cancellation).ConfigureAwait(false); progress();
            }, BodyIndexSnapshotContract.MaximumBytes);
            var receipt = await BodyIndexSnapshotArchive.WriteAsync(snapshot, output, token).ConfigureAwait(false);
            if (receipt.Length != output.Length) throw new InvalidDataException("索引快照发送长度不一致。");
            return new ArchiveTransferFrame(output.Length, Receipt: receipt);
        }
        if (!BodyIndexSnapshotProtocol.IsUpload(request.Command)) throw new ArgumentException("不支持的索引快照交接操作。");
        var begin = BodyIndexSnapshotProtocol.Copy(BodyIndexSnapshotProtocol.Read<BodyIndexSnapshotUpload>(request.Payload));
        if (request.Command == "bodyIndexSnapshotInspect" != (begin.Import is null))
            throw new ArgumentException("索引快照检查与导入请求不一致。");
        var uploaded = new TaskCompletionSource<(BodyIndexSnapshotSummary Summary, ArchiveTransferReceipt Transfer)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        BodyIndexOperationView? operation = null;
        var receiving = false;
        if (begin.Import is { } command)
            operation = admit(() => manager.StartSnapshotUpload(command, ReceiveAsync, out receiving, token));
        if (!receiving)
        {
            // Inspection and already-recorded command replays still validate
            // all supplied bytes, but a replay never admits a second task.
            _ = await ReceiveAsync(token).ConfigureAwait(false);
        }
        (BodyIndexSnapshotSummary Summary, ArchiveTransferReceipt Transfer) confirmed;
        try { confirmed = await uploaded.Task.WaitAsync(token).ConfigureAwait(false); }
        catch (Exception interrupted)
        {
            // A canceled waiter must not release the duplex connection while
            // the admitted operation still owns its input. Await real cleanup.
            try { _ = await uploaded.Task.ConfigureAwait(false); }
            catch (Exception actual) when (!ReferenceEquals(actual, interrupted))
            {
                if (actual is not OperationCanceledException { InnerException: null })
                    throw new AggregateException("索引快照传输中断及实际停止均报告故障。", interrupted, actual);
            }
            throw;
        }
        if (operation is not null) operation = manager.FindCommand(begin.OperationId) ?? operation;
        var result = new BodyIndexSnapshotUploadResult(begin.OperationId, confirmed.Summary, operation, confirmed.Transfer);
        BodyIndexSnapshotProtocol.ValidateResult(result, begin, confirmed.Transfer);
        return result;

        async Task<BodyIndexSnapshotContents> ReceiveAsync(CancellationToken operationToken)
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(operationToken, token);
                BodyIndexSnapshotContents contents;
                ArchiveTransferReceipt transfer;
                using (var input = new BodyIndexUploadReadStream(pipe, begin, cancellation =>
                    send(new(request.RequestId, true, JsonSerializer.SerializeToElement(new BodyIndexSnapshotReady(begin.OperationId, true), Protocol.Json)),
                        cancellation), progress))
                {
                    contents = await BodyIndexSnapshotArchive.ReadAsync(input, linked.Token).ConfigureAwait(false);
                    transfer = input.Receipt ?? throw new InvalidDataException("索引快照上传回执缺失。");
                    var summary = contents.Summary;
                    if (summary.Bytes != begin.Length || summary.Sha256 != transfer.Sha256 ||
                        begin.Import is { } imported && imported.SnapshotSha256 != transfer.Sha256)
                        throw new InvalidDataException("索引快照与选定内容不一致，未导入。");
                    linked.Token.ThrowIfCancellationRequested();
                }
                // Only this boundary releases the borrowed input. The durable
                // operation continues with immutable contents and its own token.
                uploaded.TrySetResult((contents.Summary, transfer));
                return contents;
            }
            catch (Exception error) { if (receiving) uploaded.TrySetException(error); throw; }
        }
    }
}

