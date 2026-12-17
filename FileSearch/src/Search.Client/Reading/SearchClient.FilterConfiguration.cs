using Search.Contracts;
using System.Text.Json;

namespace Search.Client;

public sealed partial class SearchClient
{
    public async Task<FilterModuleConfiguration?> ObserveFilterConfigurationAsync(string extension, CancellationToken token = default)
    {
        var query = JsonSerializer.SerializeToElement(new { extension }, Protocol.Json);
        _ = FilterConfigurationContract.ReadExtension(query);
        var result = await CallAsync<JsonElement>("filterConfigurationObserve", query, token).ConfigureAwait(false);
        return FilterConfigurationContract.ReadObservation(result, extension);
    }
    public async Task<FilterConfigurationState> ReadFilterConfigurationAsync(CancellationToken token = default)
    {
        var state = await CallAsync<JsonElement>("filterConfigurationState", new { }, token).ConfigureAwait(false);
        return FilterConfigurationContract.ReadState(state);
    }
    // Do not automatically calculate approval from a saved snapshot. The UI must
    // submit the digest of the exact module choices the person has reviewed.
    public async Task<FilterConfigurationState> ApplyReviewedFilterConfigurationAsync(
        FilterConfigurationChange change, CancellationToken token = default)
    {
        var frozen = FilterConfigurationContract.Freeze(change);
        FilterConfigurationContract.RequireAvailable(frozen.Enabled);
        var state = await CallAsync<JsonElement>("filterConfigurationApply", frozen, token).ConfigureAwait(false);
        return FilterConfigurationContract.ReadState(state);
    }
}
