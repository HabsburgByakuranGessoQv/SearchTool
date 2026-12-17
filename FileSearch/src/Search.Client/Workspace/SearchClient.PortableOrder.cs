using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public async Task<PortableOrderedPage> ReadPortableOrderedPageAsync(PortableOrderedPageRequest request,
        long boundary, CancellationToken token = default)
    {
        PortableViewOrder.Validate(request, boundary);
        using var content = await ReadPortableBufferAsync("portableViewOrderedPage", request,
            PortableViewContract.MaximumPageBytes, token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(content.GetBuffer().AsMemory(0, checked((int)content.Length)));
        var page = PortableWorkspaceProtocol.Read<PortableOrderedPage>(document.RootElement);
        PortableViewOrder.Validate(page, request, boundary);
        return page;
    }
}
