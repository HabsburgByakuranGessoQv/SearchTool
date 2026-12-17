using System.IO.Pipes;
using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

public sealed class ResultAnnotationOutcomeUnknownException(Guid commandId, string requestHash, Exception inner)
    : IOException("标记结果尚未确认。请保留本批操作并查询回执，不能另起批次重复保存。", inner)
{
    public Guid CommandId { get; } = commandId;
    public string RequestHash { get; } = requestHash;
}

public sealed partial class SearchClient
{
    public async Task<ResultAnnotationReadResponse> ReadResultAnnotationsAsync(ResultAnnotationReadRequest request, CancellationToken token = default)
    {
        request = ResultAnnotationContract.Copy(request);
        var payload = await AnnotationCallAsync("resultAnnotationsRead", request, token).ConfigureAwait(false);
        try { return ResultAnnotationProtocol.ReadEntries(payload, request); }
        catch (ArgumentException error) { throw new InvalidDataException("返回的标记内容无法确认。", error); }
    }

    // A missing receipt does not prove that an earlier disconnected request has
    // stopped. Keep the original command/payload for reconciliation or retry.
    public async Task<ResultAnnotationReceipt?> GetResultAnnotationReceiptAsync(Guid commandId, CancellationToken token = default)
    {
        if (commandId == Guid.Empty) throw new ArgumentException("标记批次身份无效。", nameof(commandId));
        var payload = await AnnotationCallAsync("resultAnnotationsReceipt", new ResultAnnotationReceiptRequest(commandId), token).ConfigureAwait(false);
        try { return ResultAnnotationProtocol.ReadLookup(payload, commandId); }
        catch (ArgumentException error) { throw new InvalidDataException("返回的标记回执无法确认。", error); }
    }

    public Task<ResultAnnotationReceipt> ApplyResultAnnotationsAsync(ResultAnnotationMutationRequest request, CancellationToken token = default)
    {
        request = ResultAnnotationContract.Copy(request);
        return WriteAnnotationsAsync("resultAnnotationsApply", request, request.CommandId, ResultAnnotationContract.RequestHash(request),
            receipt => ResultAnnotationProtocol.ValidateApplied(receipt, request), token);
    }

    public async Task<ResultAnnotationReceipt> UndoResultAnnotationsAsync(ResultAnnotationUndoRequest request, CancellationToken token = default)
    {
        request = ResultAnnotationContract.Copy(request);
        var original = await GetResultAnnotationReceiptAsync(request.OriginalCommandId, token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("原标记批次尚未确认，请先核对保存状态。");
        if (original.UndoOf is not null) throw new ArgumentException("只能撤销原始标记批次。", nameof(request));
        return await WriteAnnotationsAsync("resultAnnotationsUndo", request, request.CommandId, ResultAnnotationContract.RequestHash(request),
            receipt => ResultAnnotationProtocol.ValidateUndone(receipt, request, original), token).ConfigureAwait(false);
    }

    private async Task<ResultAnnotationReceipt> WriteAnnotationsAsync(string command, object request, Guid commandId, string hash,
        Func<ResultAnnotationReceipt, ResultAnnotationReceipt> validate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var payload = await AnnotationCallAsync(command, request, token).ConfigureAwait(false);
            return validate(ResultAnnotationProtocol.ReadReceipt(payload));
        }
        catch (SearchServiceException error) when (error.Code is "AnnotationConflict" or "ProtocolMismatch") { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        { throw new ResultAnnotationOutcomeUnknownException(commandId, hash, error); }
    }

    private async Task<JsonElement> AnnotationCallAsync(string command, object payload, CancellationToken token)
    {
        if (!ResultAnnotationProtocol.IsCommand(command)) throw new ArgumentException("不支持的标记操作。", nameof(command));
        ResultAnnotationContract.ValidatePayloadSize(payload);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(responseIdleTimeout);
        await using var pipe = new NamedPipeClientStream(".", LocalEndpoint.Name(dataDirectory), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var requestId = Guid.NewGuid().ToString("N");
        try
        {
            await pipe.ConnectAsync(3000, deadline.Token).ConfigureAwait(false);
            if (peerVerifier is { } verify && !verify(pipe)) throw new PeerChangedException();
            await Frames.WriteAsync(pipe, new RpcRequest(command, requestId, JsonSerializer.SerializeToElement(payload, Protocol.Json)), deadline.Token).ConfigureAwait(false);
            var raw = await Frames.ReadAsync<JsonElement>(pipe, deadline.Token).ConfigureAwait(false);
            RpcResponse response;
            try { response = ResultAnnotationProtocol.ReadResponse(raw, requestId); }
            catch (ArgumentException error) { throw new InvalidDataException("标记回应与当前操作不一致。", error); }
            if (!response.Ok) throw new SearchServiceException(response.Error!, response.ErrorCode);
            return response.Payload;
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        { throw new OperationCanceledException("标记交接已取消，保存结果仍需核对。", error, token); }
        catch (OperationCanceledException error)
        { throw new TimeoutException("等待标记回应超时，保存结果仍需核对。", error); }
        catch (JsonException error) { throw new InvalidDataException("标记回应无法读取。", error); }
    }
}

