using System.Security.Cryptography;
using Search.Application;

namespace Search.CoreHost;

// Binary proof follows a validated request header, never a JSON object or log.
// The caller must enforce a bounded header deadline, allowlist the subsequent
// operation and revalidate the registry boundary at output admission.
internal static class McpProofAuthentication
{
    internal static async Task<string> ReadAsync(Stream pipe, string connectionId,
        McpSessionCredentials credentials, CancellationToken token)
    {
        var record = new byte[48];
        try
        {
            await pipe.ReadExactlyAsync(record, token).ConfigureAwait(false);
            var session = new Guid(record.AsSpan(0, 16));
            if (session == Guid.Empty || !credentials.TryResolve(session, connectionId, record.AsSpan(16, 32), out var key))
                throw new McpAccessDeniedException();
            return key!;
        }
        finally { CryptographicOperations.ZeroMemory(record); }
    }
}
