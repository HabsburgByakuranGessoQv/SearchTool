using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    // The destination remains provisional until this method returns a verified receipt.
    public async Task<ArchiveTransferReceipt> CopyArchiveMemberAsync(ArchiveTransferRequest request, Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await CopyFramedTransferAsync("archiveTransfer", request, destination, ArchiveTransferContract.MaximumBytes, cancellationToken).ConfigureAwait(false);
    }

    // This transfers provisional records; consumers must apply reset records and publish only after success.
    public async Task<ArchiveTransferReceipt> CopyReportEvidenceAsync(HitNavigationRequest request, Stream destination,
        CancellationToken cancellationToken = default, bool includeSource = false)
    {
        HitNavigationContract.Validate(request);
        return await CopyFramedTransferAsync("reportEvidence", new ReportEvidenceRequest(request, includeSource), destination, long.MaxValue, cancellationToken).ConfigureAwait(false);
    }

    public Task<ArchiveTransferReceipt> CopyReportTermEvidenceAsync(HitNavigationRequest request, Stream destination,
        CancellationToken cancellationToken = default)
    {
        HitNavigationContract.Validate(request);
        return CopyFramedTransferAsync("reportTermEvidence", request, destination, ReportTermEvidenceContract.MaximumBytes, cancellationToken);
    }

    private async Task<ArchiveTransferReceipt> CopyFramedTransferAsync(string command, object request, Stream destination,
        long maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("请选择可写入的临时文件。", nameof(destination));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(responseIdleTimeout);
        await using var pipe = new NamedPipeClientStream(".", LocalEndpoint.Name(dataDirectory), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var id = Guid.NewGuid().ToString("N");
        try
        {
            await pipe.ConnectAsync(3000, deadline.Token).ConfigureAwait(false);
            if (peerVerifier is { } verify && !verify(pipe)) throw new PeerChangedException();
            var rpc = new RpcRequest(command, id, JsonSerializer.SerializeToElement(request, Protocol.Json));
            await Frames.WriteAsync(pipe, rpc, deadline.Token).ConfigureAwait(false);
            return await ReceiveArchiveTransferAsync(pipe, id, destination,
                () => deadline.CancelAfter(responseIdleTimeout), deadline.Token, maximumBytes).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested && error.CancellationToken == deadline.Token)
        { throw new OperationCanceledException(error.Message, error, cancellationToken); }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("等待文件交接超时，请稍后重试。", error); }
        catch (InvalidDataException) { throw; }
        catch (JsonException error) { throw new InvalidDataException("文件交接信息无效，请重试。", error); }
        catch (IOException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("文件交接中断，请重试。", error);
        }
    }

    internal static async Task<ArchiveTransferReceipt> ReceiveArchiveTransferAsync(Stream input, string requestId,
        Stream destination, Action progress, CancellationToken token, long maximumBytes = ArchiveTransferContract.MaximumBytes)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(progress);
        if (string.IsNullOrWhiteSpace(requestId) || !destination.CanWrite || maximumBytes < 0) throw new ArgumentException("文件交接信息无效。");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long offset = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var reply = await Frames.ReadAsync<RpcResponse>(input, token).ConfigureAwait(false);
            if (reply.RequestId != requestId) throw new InvalidDataException("文件交接响应不一致。");
            if (reply.WaitingForReadBudget || reply.ReadingProgress)
            {
                if (!reply.Ok || reply.WaitingForReadBudget && reply.ReadingProgress || reply.Error is not null ||
                    reply.ErrorCode is not null || reply.Payload.ValueKind != JsonValueKind.Null)
                    throw new InvalidDataException("文件交接等待信息无效。");
                progress(); continue;
            }
            if (!reply.Ok)
            {
                if (reply.ErrorCode == "ReadTimeout") throw new TimeoutException(reply.Error ?? "等待文件交接超时。");
                throw new SearchServiceException(reply.Error ?? "文件交接未完成。", reply.ErrorCode);
            }
            if (reply.Error is not null || reply.ErrorCode is not null || reply.Payload.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("文件交接信息无效。");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in reply.Payload.EnumerateObject())
                if (!names.Add(property.Name) || property.Name is not ("offset" or "data" or "receipt"))
                    throw new InvalidDataException("文件交接信息无效。");
            if (!names.Contains("offset") || names.Contains("data") == names.Contains("receipt"))
                throw new InvalidDataException("文件交接信息无效。");
            if (names.Contains("receipt"))
            {
                var receiptElement = reply.Payload.GetProperty("receipt");
                if (receiptElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("文件交接回执无效。");
                var fields = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in receiptElement.EnumerateObject())
                    if (!fields.Add(property.Name) || property.Name is not ("length" or "sha256"))
                        throw new InvalidDataException("文件交接回执无效。");
                if (fields.Count != 2) throw new InvalidDataException("文件交接回执无效。");
            }
            var frame = reply.Payload.Deserialize<ArchiveTransferFrame>(Protocol.Json)
                ?? throw new InvalidDataException("文件交接信息无效。");
            if (frame.Offset != offset) throw new InvalidDataException("文件交接位置不连续。");
            if (frame.Data is { } data)
            {
                if (data.Length is < 1 or > ArchiveTransferContract.ChunkSize ||
                    data.Length > maximumBytes - offset)
                    throw new InvalidDataException("文件交接内容长度无效。");
                hash.AppendData(data);
                await destination.WriteAsync(data, token).ConfigureAwait(false);
                offset += data.Length;
                progress();
                continue;
            }
            var receipt = frame.Receipt ?? throw new InvalidDataException("文件交接回执缺失。");
            var actual = Convert.ToHexString(hash.GetHashAndReset());
            if (receipt.Length != offset || receipt.Sha256 is not { Length: 64 } ||
                !string.Equals(receipt.Sha256, actual, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("文件交接内容校验失败。");
            token.ThrowIfCancellationRequested();
            return receipt with { Sha256 = actual };
        }
    }
}
