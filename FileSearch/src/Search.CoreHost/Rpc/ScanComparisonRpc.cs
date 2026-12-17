using Search.Application;
using Search.Contracts;

namespace Search.CoreHost;

internal static class ScanComparisonRpc
{
    internal static ScanComparisonPage Run(IScanComparisonStore store, RpcRequest request, CancellationToken token)
    {
        if (request.Command != ScanComparisonProtocol.Command) throw new ArgumentException("不支持的扫描对照操作。");
        token.ThrowIfCancellationRequested();
        var query = ScanComparisonProtocol.ReadQuery(request.Payload);
        var page = store.QueryComparison(query, token);
        token.ThrowIfCancellationRequested();
        return ScanComparisonDecisions.ValidatePage(page, query);
    }
}

