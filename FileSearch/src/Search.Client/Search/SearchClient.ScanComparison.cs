using System.IO.Pipes;
using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public async Task<ScanComparisonPage> QueryScanComparisonAsync(ScanComparisonQuery query,
        ScanComparisonContext? expectedContext = null, CancellationToken token = default)
    {
        query = ScanComparisonQueryContract.Copy(query);
        if (query.Cursor is not null && expectedContext is null)
            throw new ArgumentException("继续对照时必须保留首次返回的两次扫描边界。");
        if (expectedContext is not null) ScanComparisonDecisions.ValidateContext(expectedContext);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(responseIdleTimeout);
        await using var pipe = new NamedPipeClientStream(".", LocalEndpoint.Name(dataDirectory), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var id = Guid.NewGuid().ToString("N");
        try
        {
            await pipe.ConnectAsync(3000, deadline.Token).ConfigureAwait(false);
            if (peerVerifier is { } verify && !verify(pipe)) throw new PeerChangedException();
            await Frames.WriteAsync(pipe, new RpcRequest(ScanComparisonProtocol.Command, id,
                JsonSerializer.SerializeToElement(query, Protocol.Json)), deadline.Token).ConfigureAwait(false);
            while (true)
            {
                var raw = await Frames.ReadAsync<JsonElement>(pipe, deadline.Token).ConfigureAwait(false);
                var response = ScanComparisonProtocol.ReadResponse(raw, id);
                if (response.WaitingForReadBudget || response.ReadingProgress)
                {
                    deadline.CancelAfter(responseIdleTimeout); continue;
                }
                if (!response.Ok)
                {
                    if (response.ErrorCode == "ReadTimeout") throw new TimeoutException(response.Error);
                    throw new SearchServiceException(response.Error!, response.ErrorCode);
                }
                var page = ScanComparisonProtocol.ReadPage(response.Payload, query, expectedContext);
                token.ThrowIfCancellationRequested();
                return page;
            }
        }
        catch (ArgumentException error) { throw new InvalidDataException("扫描对照回应与已固定的观察或变化结论不一致。", error); }
        catch (JsonException error) { throw new InvalidDataException("扫描对照回应无法读取。", error); }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        { throw new OperationCanceledException("扫描对照读取已取消。", error, token); }
        catch (OperationCanceledException error)
        { throw new TimeoutException("等待扫描对照超时，请重新读取。", error); }
    }
}

