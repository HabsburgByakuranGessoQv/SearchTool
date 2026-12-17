using System.Runtime.Versioning;
using Search.Application;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.CoreHost;

// The retained scope checks all roots and exclusions of each selected stored
// job against the desktop-selected roots. Result items require additional checks.
[SupportedOSPlatform("windows")]
internal static class McpHistoryApprovalValidator
{
    internal static Task<IMcpAuthorizationScope> ValidateAsync(McpDesktopApproval approval, IResultStore store, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(approval); ArgumentNullException.ThrowIfNull(store);
        IMcpAuthorizationScope scope = McpApprovalPathScope.Open(approval.Roots, approval.Jobs,
            (id, cancellation) => store.GetJob(id, cancellation), token);
        return Task.FromResult(scope);
    }
}
