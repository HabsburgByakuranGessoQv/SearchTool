using System.Security.Cryptography;
using System.Text.Json;
using Search.Application;
using Search.Contracts;

namespace Search.CoreHost;

// Dormant admin handler. The caller supplies a bounded read/work deadline and
// writes the response only after this returns. Raw authority proof is wiped.
internal static class McpDesktopAdminProtocol
{
    internal static async Task<object> HandleAsync(Stream stream, RpcRequest request,
        McpDesktopAuthority authority, Func<McpDesktopApproval, CancellationToken, Task<IMcpAuthorizationScope>> validateApproval,
        McpScopeQuarantine quarantine, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(validateApproval);
        ArgumentNullException.ThrowIfNull(quarantine);
        if (request.ProtocolVersion != Protocol.Version || string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > 128 ||
            request.Payload.ValueKind != JsonValueKind.Object) throw new InvalidDataException("审批请求无效。");
        var allowed = request.Command switch
        {
            "mcpDesktopPending" => Array.Empty<string>(),
            "mcpDesktopConnections" => Array.Empty<string>(),
            "mcpDesktopApprove" => new[] { "sessionId", "jobs", "roots", "allowContent" },
            "mcpDesktopRetire" => new[] { "sessionId" },
            "mcpDesktopState" => Array.Empty<string>(),
            "mcpDesktopSetEnabled" => new[] { "enabled" },
            _ => throw new McpAccessDeniedException()
        };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in request.Payload.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw new InvalidDataException("审批请求无效。");
        if (seen.Count != allowed.Length) throw new InvalidDataException("审批请求无效。");
        var proof = new byte[32];
        try
        {
            using (var proofDeadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                proofDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                await stream.ReadExactlyAsync(proof, proofDeadline.Token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            switch (request.Command)
            {
                case "mcpDesktopPending": return authority.Pending(proof);
                case "mcpDesktopConnections": return authority.Connections(proof);
                case "mcpDesktopState": return new McpDesktopEnabled(authority.Enabled(proof));
                case "mcpDesktopSetEnabled":
                    var setting = request.Payload.Deserialize<McpDesktopEnabled>(Protocol.Json) ?? throw new InvalidDataException("审批请求无效。");
                    if (setting.Enabled) quarantine.Commit(() => { token.ThrowIfCancellationRequested(); authority.SetEnabledAsync(proof, true).GetAwaiter().GetResult(); });
                    else await authority.SetEnabledAsync(proof, false).WaitAsync(token).ConfigureAwait(false);
                    return true;
                case "mcpDesktopApprove":
                    var approval = request.Payload.Deserialize<McpDesktopApproval>(Protocol.Json) ?? throw new InvalidDataException("审批请求无效。");
                    if (approval.SessionId == Guid.Empty || approval.Jobs is null || approval.Roots is null ||
                        approval.Jobs.Length is < 1 or > 1000 || approval.Roots.Length is < 1 or > 32 ||
                        approval.Jobs.Any(id => !McpIdentity.IsValid(id)) || approval.Jobs.Distinct(StringComparer.Ordinal).Count() != approval.Jobs.Length ||
                        approval.Roots.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("审批请求无效。");
                    var jobs = (string[])approval.Jobs.Clone(); var roots = (string[])approval.Roots.Clone();
                    var validationRequest = new McpDesktopApproval(approval.SessionId, (string[])jobs.Clone(), (string[])roots.Clone(), approval.AllowContent);
                    if (!authority.Pending(proof).Any(item => item.SessionId == approval.SessionId)) throw new McpAccessDeniedException();
                    // The future production validator must confirm selected jobs and
                    // applicable path grants; the proof is checked again after await.
                    quarantine.EnsureSafe();
                    IMcpAuthorizationScope? scope = null;
                    try
                    {
                        scope = await validateApproval(validationRequest, token).ConfigureAwait(false) ?? throw new InvalidDataException("授权范围无法确认。");
                        token.ThrowIfCancellationRequested();
                        if (!jobs.SequenceEqual(validationRequest.Jobs, StringComparer.Ordinal) || !roots.SequenceEqual(validationRequest.Roots, StringComparer.Ordinal))
                            throw new InvalidDataException("授权范围已变化，请重新确认。");
                        quarantine.Commit(() => authority.Approve(proof, approval.SessionId, jobs, scope, approval.AllowContent));
                        scope = null; // Ownership transferred only after a successful grant.
                        return true;
                    }
                    finally { if (scope is not null) quarantine.ReleaseOrRetain(scope); }
                default:
                    var retirement = request.Payload.Deserialize<McpDesktopRetirement>(Protocol.Json) ?? throw new InvalidDataException("审批请求无效。");
                    if (retirement.SessionId == Guid.Empty) throw new InvalidDataException("审批请求无效。");
                    await authority.RetireAndDrainAsync(proof, retirement.SessionId).WaitAsync(token).ConfigureAwait(false);
                    return true;
            }
        }
        finally { CryptographicOperations.ZeroMemory(proof); }
    }
}
