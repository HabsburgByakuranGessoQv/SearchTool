using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private async Task<ResultItem> ReadOrdinaryDocumentAsync(Run run, DiscoveredResource resource)
    {
        var request = run.Info.Request;
        if (request.CompressedDocumentMode != CompressedDocumentReadMode.Deep)
            return await ReadAsync(run, resource).ConfigureAwait(false);
        DeepDocumentSearch.RequireAvailable(request);
        var extension = Path.GetExtension(resource.Path);
        if (!SelectedContentSourceContract.SupportsRawParts(extension) ||
            DocumentReaderSelection.IsDisabled(request.DocumentReaders, extension))
            return await ReadAsync(run, resource).ConfigureAwait(false);
        return (await ReadWithFallbackAsync(run, resource).ConfigureAwait(false)).Result;
    }

    // Public availability remains closed; both physical passes reuse existing
    // matching, layout, count, cancellation and cleanup code without recursion.
    private Task<WholeExpressionFallbackScan.Outcome> ReadWithFallbackAsync(Run run, DiscoveredResource resource)
    {
        return WholeExpressionFallbackScan.RunAsync(run.Info.Request,
            (options, token) =>
            {
                token.ThrowIfCancellationRequested();
                return ReadAsync(run, resource, selectedOptions: options);
            }, run.Cancellation.Token);
    }
}
