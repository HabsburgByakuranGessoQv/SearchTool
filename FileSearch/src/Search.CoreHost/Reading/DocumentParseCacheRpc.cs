using Search.Contracts;
using Search.Infrastructure.Reading;

namespace Search.CoreHost;

internal static class DocumentParseCacheRpc
{
    internal static Task<DocumentParseCacheState> RunAsync(LocalContentReader reader, RpcRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.Command is "documentParseCacheApply" or "documentParseCachePersist")
        {
            var change = DocumentParseCacheContract.ReadApply(request.Payload);
            return reader.ApplyDocumentParseCachePreferenceAsync(change.Enabled, request.Command == "documentParseCachePersist", token);
        }
        DocumentParseCacheContract.Empty(request.Payload);
        return request.Command switch
        {
            "documentParseCacheState" => reader.ReadDocumentParseCacheStateAsync(token),
            "documentParseCacheClear" => reader.ClearDocumentParseCacheWithStateAsync(token),
            _ => throw new ArgumentException("不支持的解析缓存操作。")
        };
    }
}
