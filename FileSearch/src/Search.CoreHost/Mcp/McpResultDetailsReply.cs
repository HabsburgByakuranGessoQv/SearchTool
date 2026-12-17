using System.Text.Json;
using Search.Application;
using Search.Contracts;

namespace Search.CoreHost;

internal sealed class McpResultDetailsReply(McpSessionRegistry registry, McpRevisionRequest authorization,
    McpResultDetailsReader.Details details) : IMcpReadReply
{
    public void ValidateForSend() => registry.ValidateRevision(authorization);
    public JsonElement SerializeValidated()
    {
        ValidateForSend();
        return JsonSerializer.SerializeToElement(new { details.ItemId, details.Sequence, details.Match, details.Coverage,
            details.MatchCount, details.CountComplete, details.Rules, details.SavedRuleTotal, details.Positions,
            details.SavedPositionTotal, authorization.Revision, authorization.ScopeId }, Protocol.Json);
    }
}
