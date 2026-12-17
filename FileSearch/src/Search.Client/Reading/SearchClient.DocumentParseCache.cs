using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public Task<DocumentParseCacheState> ReadDocumentParseCacheStateAsync(CancellationToken token = default) =>
        DocumentCacheCallAsync("documentParseCacheState", new { }, token);

    public Task<DocumentParseCacheState> ApplyDocumentParseCachePreferenceAsync(bool enabled, CancellationToken token = default) =>
        DocumentCacheCallAsync("documentParseCacheApply", new DocumentParseCacheApply(enabled), token);

    public Task<DocumentParseCacheState> ApplyDocumentParsePersistencePreferenceAsync(bool enabled, CancellationToken token = default) =>
        DocumentCacheCallAsync("documentParseCachePersist", new DocumentParseCacheApply(enabled), token);

    public Task<DocumentParseCacheState> ClearDocumentParseCacheAsync(CancellationToken token = default) =>
        DocumentCacheCallAsync("documentParseCacheClear", new { }, token);

    private async Task<DocumentParseCacheState> DocumentCacheCallAsync(string command, object request, CancellationToken token)
    {
        var state = await CallAsync<DocumentParseCacheState>(command, request, token).ConfigureAwait(false);
        DocumentParseCacheContract.Validate(state);
        return state;
    }
}
