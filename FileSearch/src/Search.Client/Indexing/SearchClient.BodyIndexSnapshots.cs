using System.IO.Pipes;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public Task<ArchiveTransferReceipt> CopyBodyIndexSnapshotAsync(BodyIndexSnapshotCopy selection, Stream destination,
        CancellationToken token = default)
    {
        BodyIndexSnapshotProtocol.Validate(selection);
        return CopyFramedTransferAsync("bodyIndexSnapshotCopy", selection, destination, BodyIndexSnapshotContract.MaximumBytes, token);
    }
    public Task<BodyIndexSnapshotUploadResult> InspectBodyIndexSnapshotAsync(string operationId, Stream source, long length,
        CancellationToken token = default) => UploadIndexSnapshotAsync(new(operationId, length, null), source, token);
    public Task<BodyIndexSnapshotUploadResult> ImportBodyIndexSnapshotAsync(BodyIndexSnapshotImport command, Stream source, long length,
        CancellationToken token = default)
    {
        var copy = BodyIndexSnapshotContract.Copy(command);
        return UploadIndexSnapshotAsync(new(copy.CommandId, length, copy), source, token);
    }
    public async Task<BodyIndexBuildReceipt> ReadBodyIndexSnapshotImportReceiptAsync(BodyIndexSnapshotImport command,
        CancellationToken token = default)
    {
        command = BodyIndexSnapshotContract.Copy(command);
        var receipt = await CallAsync<BodyIndexBuildReceipt>("bodyIndexSnapshotImportReceipt", command, token).ConfigureAwait(false);
        if (receipt.CommandId != command.CommandId || receipt.IndexId != command.IndexId || !Enum.IsDefined(receipt.State))
            throw InvalidIndexReply();
        return receipt;
    }
    private async Task<BodyIndexSnapshotUploadResult> UploadIndexSnapshotAsync(BodyIndexSnapshotUpload original, Stream source, CancellationToken token)
    {
        var begin = BodyIndexSnapshotProtocol.Copy(original);
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead) throw new ArgumentException("索引快照来源不可读。", nameof(source));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(responseIdleTimeout);
        await using var pipe = new NamedPipeClientStream(".", LocalEndpoint.Name(dataDirectory), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(3000, deadline.Token).ConfigureAwait(false);
            if (peerVerifier is { } verify && !verify(pipe)) throw new PeerChangedException();
            var id = Guid.NewGuid().ToString("N");
            var command = begin.Import is null ? "bodyIndexSnapshotInspect" : "bodyIndexSnapshotImport";
            void Progress() => deadline.CancelAfter(responseIdleTimeout);
            await Frames.WriteAsync(pipe, new RpcRequest(command, id, JsonSerializer.SerializeToElement(begin, Protocol.Json)), deadline.Token).ConfigureAwait(false);
            var ready = BodyIndexSnapshotProtocol.Read<BodyIndexSnapshotReady>(
                await ReceiveIndexSnapshotReplyAsync(pipe, id, Progress, deadline.Token).ConfigureAwait(false));
            if (!ready.Ready || ready.OperationId != begin.OperationId) throw new InvalidDataException("索引快照上传准备身份不一致。");
            return await UploadIndexSnapshotFramesAsync(pipe, id, source, begin, Progress, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        { throw new OperationCanceledException(error.Message, error, token); }
        catch (OperationCanceledException error)
        { throw new TimeoutException("索引快照交接超时。如在导入，请保留原操作标识并核对结果，不要重复导入。", error); }
        catch (JsonException error) { throw new InvalidDataException("索引快照交接信息无效。", error); }
    }
    internal static async Task<BodyIndexSnapshotUploadResult> UploadIndexSnapshotFramesAsync(Stream pipe, string requestId,
        Stream source, BodyIndexSnapshotUpload original, Action progress, CancellationToken token)
    {
        var begin = BodyIndexSnapshotProtocol.Copy(original);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var receiving = ReceiveIndexSnapshotReplyAsync(pipe, requestId, progress, stop.Token);
        var sending = SendIndexSnapshotAsync(pipe, source, begin, progress, stop.Token);
        BodyIndexSnapshotUploadResult? result = null;
        var failures = new List<Exception>();
        try
        {
            var first = await Task.WhenAny(sending, receiving).ConfigureAwait(false);
            if (first == receiving) await receiving.ConfigureAwait(false);
            var sent = await sending.ConfigureAwait(false);
            result = BodyIndexSnapshotProtocol.Read<BodyIndexSnapshotUploadResult>(await receiving.ConfigureAwait(false));
            BodyIndexSnapshotProtocol.ValidateResult(result, begin, sent);
        }
        catch (Exception error) { Add(error); }
        try { await stop.CancelAsync().ConfigureAwait(false); } catch (Exception error) { Add(error); }
        // Drain both directions before releasing the borrowed pipe and source.
        // Preserve secondary faults except cancellation caused by this cleanup.
        await Drain(sending).ConfigureAwait(false); await Drain(receiving).ConfigureAwait(false);
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1) throw new AggregateException("索引快照传输和停止发生多个故障，原操作需核对。", failures);
        return result ?? throw new InvalidDataException("索引快照回执缺失。");

        void Add(Exception error) { if (!failures.Any(existing => ReferenceEquals(existing, error))) failures.Add(error); }
        async Task Drain(Task task)
        {
            try { await task.ConfigureAwait(false); }
            catch (OperationCanceledException error) when (failures.Count > 0 && stop.IsCancellationRequested && error.InnerException is null) { }
            catch (Exception error) { Add(error); }
        }
    }
    private static async Task<ArchiveTransferReceipt> SendIndexSnapshotAsync(Stream pipe, Stream source,
        BodyIndexSnapshotUpload begin, Action progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ArchiveTransferContract.ChunkSize]; long offset = 0;
        try
        {
            while (offset < begin.Length)
            {
                var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, begin.Length - offset)), token).ConfigureAwait(false);
                if (count == 0) throw new InvalidDataException("索引快照来源在交接期间缩短。");
                hash.AppendData(buffer, 0, count);
                var chunk = buffer.AsSpan(0, count).ToArray();
                try { await Frames.WriteAsync(pipe, new BodyIndexSnapshotFrame(begin.OperationId, offset, chunk), token).ConfigureAwait(false); }
                finally { CryptographicOperations.ZeroMemory(chunk); }
                offset += count; progress();
            }
            if (await source.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                throw new InvalidDataException("索引快照来源在交接期间增长。");
            var receipt = new ArchiveTransferReceipt(offset, Convert.ToHexString(hash.GetHashAndReset()));
            if (begin.Import is { } import && import.SnapshotSha256 != receipt.Sha256)
                throw new InvalidDataException("本次索引快照与此前检查的文件不同，未发送最终导入确认。");
            await Frames.WriteAsync(pipe, new BodyIndexSnapshotFrame(begin.OperationId, offset, Receipt: receipt), token).ConfigureAwait(false);
            progress(); return receipt;
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
    internal static async Task<JsonElement> ReceiveIndexSnapshotReplyAsync(Stream pipe, string requestId, Action progress, CancellationToken token)
    {
        while (true)
        {
            var reply = BodyIndexSnapshotProtocol.ReadResponse(await Frames.ReadAsync<JsonElement>(pipe, token).ConfigureAwait(false));
            if (reply.RequestId != requestId) throw new InvalidDataException("索引快照回应身份不一致。");
            if (reply.WaitingForReadBudget || reply.ReadingProgress)
            {
                if (!reply.Ok || reply.WaitingForReadBudget && reply.ReadingProgress || reply.Error is not null ||
                    reply.ErrorCode is not null || reply.Payload.ValueKind != JsonValueKind.Null) throw InvalidIndexReply();
                progress(); continue;
            }
            if (!reply.Ok)
            {
                if (reply.Payload.ValueKind != JsonValueKind.False || string.IsNullOrWhiteSpace(reply.Error)) throw InvalidIndexReply();
                if (reply.ErrorCode == "ReadTimeout") throw new TimeoutException(reply.Error);
                throw new SearchServiceException(reply.Error, reply.ErrorCode);
            }
            if (reply.Error is not null || reply.ErrorCode is not null || reply.Payload.ValueKind != JsonValueKind.Object) throw InvalidIndexReply();
            progress(); return reply.Payload;
        }
    }
}

