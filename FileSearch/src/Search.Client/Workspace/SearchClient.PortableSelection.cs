using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public async Task<PortableViewSelection> ReadPortableViewSelectionAsync(PortableViewSelection request, long boundary,
        CancellationToken token = default)
    {
        var copy = PortableViewSelectionContract.Copy(request, boundary);
        var raw = await PortableCallAsync("portableViewSelection", copy, token).ConfigureAwait(false);
        var result = PortableWorkspaceProtocol.Read<PortableViewSelection>(raw);
        return PortableViewSelectionContract.Validate(result, copy, boundary);
    }
}
