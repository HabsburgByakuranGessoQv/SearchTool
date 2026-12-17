using Search.Contracts;
using Search.Infrastructure.Reading;

namespace Search.CoreHost;

internal static class FilterConfigurationRpc
{
    internal static Task<FilterConfigurationState> RunAsync(LocalContentReader reader, RpcRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.Command == "filterConfigurationApply")
            return reader.ApplyReviewedFilterConfigurationAsync(FilterConfigurationContract.ReadChange(request.Payload), token);
        if (request.Command != "filterConfigurationState") throw new ArgumentException("IFilter配置命令无效。");
        DocumentParseCacheContract.Empty(request.Payload);
        return Task.FromResult(reader.ReadFilterConfigurationState());
    }
}
