using Search.Contracts;
using Search.Infrastructure.Reading;

namespace Search.CoreHost;

internal static class ConverterConfigurationRpc
{
    internal static Task<ExternalConverterState> RunAsync(LocalContentReader reader, RpcRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.Command == "converterConfigurationApply")
            return reader.ApplyReviewedConverterConfigurationAsync(ConverterConfigurationProtocol.ReadReview(request.Payload), token);
        if (request.Command != "converterConfigurationState") throw new ArgumentException("转换器配置命令无效。");
        DocumentParseCacheContract.Empty(request.Payload);
        return Task.FromResult(reader.ReadConverterConfigurationState());
    }
}
