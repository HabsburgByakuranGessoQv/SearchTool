using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public async Task<PortableWorkspaceImportReceipt> SavePortableWorkspaceAsync(PortableWorkspaceExportCommand request,
        CancellationToken token = default)
    {
        var copy = PortableWorkspaceExportContract.Copy(request);
        var raw = await PortableCallAsync("portableCreate", copy, token).ConfigureAwait(false);
        var result = PortableWorkspaceProtocol.Read<PortableWorkspaceImportReceipt>(raw);
        PortableWorkspaceExportContract.ValidateReceipt(result, copy);
        return result;
    }

    public async Task<PortableWorkspaceEntry[]> ListPortableWorkspacesAsync(CancellationToken token = default)
    {
        var raw = await PortableCallAsync("portableList", new { }, token).ConfigureAwait(false);
        var result = PortableWorkspaceProtocol.Read<PortableWorkspaceList>(raw);
        PortableWorkspaceProtocol.ValidateList(result.Entries);
        return result.Entries;
    }

    // Use the original operation ID after an interrupted import. A failed
    // lookup is not proof that a still-running upload will never commit.
    public async Task<PortableWorkspaceImportReceipt> ReadPortableImportReceiptAsync(string operationId, CancellationToken token = default)
    {
        PortableWorkspaceProtocol.SavedId(operationId);
        var raw = await PortableCallAsync("portableImportReceipt", new PortableWorkspaceCommand(operationId), token).ConfigureAwait(false);
        var result = PortableWorkspaceProtocol.Read<PortableWorkspaceImportReceipt>(raw);
        PortableWorkspaceProtocol.ValidateReceipt(result, operationId);
        return result;
    }

    public Task<ArchiveTransferReceipt> CopyPortableWorkspaceAsync(PortableWorkspaceCommand selection,
        Stream destination, CancellationToken token = default)
    {
        PortableWorkspaceProtocol.Validate(selection);
        return CopyFramedTransferAsync("portableCopy", selection, destination, PortableWorkspaceContract.MaximumBytes, token);
    }

    // The caller retains this ID and the source until a verified receipt is
    // obtained. This method never retries an uncertain upload under a new ID.
    public async Task<PortableWorkspaceImportReceipt> ImportPortableWorkspaceAsync(string operationId,
        Stream source, long length, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead) throw new ArgumentException("会话来源不可读取。", nameof(source));
        var begin = new PortableUploadBegin(operationId, length);
        PortableWorkspaceProtocol.Validate(begin);
        return await WithPortableConnectionAsync(async (pipe, id, progress, cancellation) =>
        {
            await Frames.WriteAsync(pipe, new RpcRequest("portableImport", id,
                JsonSerializer.SerializeToElement(begin, Protocol.Json)), cancellation).ConfigureAwait(false);
            var raw = await ReceivePortableReplyAsync(pipe, id, progress, cancellation).ConfigureAwait(false);
            var ready = PortableWorkspaceProtocol.Read<PortableUploadReady>(raw);
            if (!ready.Ready || ready.OperationId != operationId) throw new InvalidDataException("会话上传准备状态无法确认。");
            progress();
            return await UploadPortableAsync(pipe, id, source, begin, progress, cancellation).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    internal static async Task<PortableWorkspaceImportReceipt> UploadPortableAsync(Stream pipe, string requestId,
        Stream source, PortableUploadBegin begin, Action progress, CancellationToken token)
    {
        PortableWorkspaceProtocol.Validate(begin);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var receiving = ReceivePortableReplyAsync(pipe, requestId, progress, stop.Token);
        var sending = SendPortableAsync(pipe, source, begin, progress, stop.Token);
        try
        {
            var first = await Task.WhenAny(sending, receiving).ConfigureAwait(false);
            // An error must abort a blocked writer promptly. A successful reply
            // may race the final local write continuation, so finish that write
            // and compare the complete hash before accepting the receipt.
            if (first == receiving) await receiving.ConfigureAwait(false);
            var sent = await sending.ConfigureAwait(false);
            var raw = await receiving.ConfigureAwait(false);
            var result = PortableWorkspaceProtocol.Read<PortableUploadReceipt>(raw);
            PortableWorkspaceProtocol.ValidateUploadReceipt(result, begin.OperationId, sent);
            return result.Saved;
        }
        finally
        {
            stop.Cancel();
            // Both pipe directions must stop before the caller can release it.
            try { await sending.ConfigureAwait(false); } catch { }
            try { await receiving.ConfigureAwait(false); } catch { }
        }
    }

    private static async Task<ArchiveTransferReceipt> SendPortableAsync(Stream pipe, Stream source,
        PortableUploadBegin begin, Action progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ArchiveTransferContract.ChunkSize];
        long offset = 0;
        while (offset < begin.Length)
        {
            var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, begin.Length - offset)), token).ConfigureAwait(false);
            if (count == 0) throw new InvalidDataException("会话来源在上传期间缩短。");
            hash.AppendData(buffer, 0, count);
            await Frames.WriteAsync(pipe, new PortableUploadFrame(begin.OperationId, offset, buffer.AsSpan(0, count).ToArray()), token).ConfigureAwait(false);
            offset += count; progress();
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
            throw new InvalidDataException("会话来源在上传期间增长。");
        var receipt = new ArchiveTransferReceipt(offset, Convert.ToHexString(hash.GetHashAndReset()));
        await Frames.WriteAsync(pipe, new PortableUploadFrame(begin.OperationId, offset, Receipt: receipt), token).ConfigureAwait(false);
        progress();
        return receipt;
    }

    private Task<JsonElement> PortableCallAsync(string command, object payload, CancellationToken token) =>
        WithPortableConnectionAsync(async (pipe, id, progress, cancellation) =>
        {
            await Frames.WriteAsync(pipe, new RpcRequest(command, id,
                JsonSerializer.SerializeToElement(payload, Protocol.Json)), cancellation).ConfigureAwait(false);
            return await ReceivePortableReplyAsync(pipe, id, progress, cancellation).ConfigureAwait(false);
        }, token);

    private async Task<T> WithPortableConnectionAsync<T>(
        Func<Stream, string, Action, CancellationToken, Task<T>> action, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(responseIdleTimeout);
        await using var pipe = new NamedPipeClientStream(".", LocalEndpoint.Name(dataDirectory), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(3000, deadline.Token).ConfigureAwait(false);
            if (peerVerifier is { } verify && !verify(pipe)) throw new PeerChangedException();
            return await action(pipe, Guid.NewGuid().ToString("N"),
                () => deadline.CancelAfter(responseIdleTimeout), deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        { throw new OperationCanceledException(error.Message, error, token); }
        catch (OperationCanceledException error)
        { throw new TimeoutException("等待会话交接超时。若正在保存或导入，请先按原保存标识检查结果。", error); }
        catch (JsonException error) { throw new InvalidDataException("会话交接信息无效。", error); }
    }

    internal static async Task<JsonElement> ReceivePortableReplyAsync(Stream pipe, string id, Action progress, CancellationToken token)
    {
        while (true)
        {
            var raw = await Frames.ReadAsync<JsonElement>(pipe, token).ConfigureAwait(false);
            var reply = PortableWorkspaceProtocol.ReadResponse(raw);
            if (reply.RequestId != id) throw new InvalidDataException("会话交接响应不一致。");
            if (reply.WaitingForReadBudget || reply.ReadingProgress)
            {
                if (!reply.Ok || reply.WaitingForReadBudget && reply.ReadingProgress || reply.Error is not null ||
                    reply.ErrorCode is not null || reply.Payload.ValueKind != JsonValueKind.Null)
                    throw new InvalidDataException("会话交接进度信息无效。");
                progress(); continue;
            }
            if (!reply.Ok)
            {
                if (reply.Payload.ValueKind != JsonValueKind.False || string.IsNullOrWhiteSpace(reply.Error))
                    throw new InvalidDataException("会话交接失败信息无效。");
                if (reply.ErrorCode == "ReadTimeout") throw new TimeoutException(reply.Error);
                throw new SearchServiceException(reply.Error, reply.ErrorCode);
            }
            if (reply.Error is not null || reply.ErrorCode is not null || reply.Payload.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("会话交接信息无效。");
            progress();
            return reply.Payload;
        }
    }
}
