using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public async Task<ExternalConverterState> ReadConverterConfigurationAsync(CancellationToken token = default) =>
        ConverterConfigurationProtocol.ReadState(await CallAsync<JsonElement>("converterConfigurationState", new { }, token).ConfigureAwait(false));
    public async Task<ExternalConverterState> ApplyReviewedConverterConfigurationAsync(ExternalConverterReview review, CancellationToken token = default)
    {
        var frozen = ExternalConverterReviewContract.Freeze(review);
        if (frozen.Enable && !ExternalConverterContract.Available) throw new NotSupportedException("外部转换器执行尚未开放。");
        return ConverterConfigurationProtocol.ReadState(await CallAsync<JsonElement>("converterConfigurationApply", frozen, token).ConfigureAwait(false));
    }
}
