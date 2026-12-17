using System.Text.Json;
using Search.Application;
using Search.Contracts;

namespace Search.CoreHost;

// Serializing a page is itself guarded; the adapter must still acquire an
// output lease before returning it to an MCP client.
internal sealed class McpResultPageReply(McpSessionRegistry registry, McpRevisionRequest authorization,
    McpResultPageReader.Page page) : IMcpReadReply
{
    public void ValidateForSend() => registry.ValidateRevision(authorization);
    public JsonElement SerializeValidated()
    {
        ValidateForSend();
        return JsonSerializer.SerializeToElement(new { page.Items, page.Boundary, page.NextCursor,
            authorization.Revision, authorization.ScopeId }, Protocol.Json);
    }
}
