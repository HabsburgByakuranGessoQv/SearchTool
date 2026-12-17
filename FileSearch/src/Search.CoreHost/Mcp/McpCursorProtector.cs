using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Search.Contracts;

namespace Search.CoreHost;

// Process-local tokens bind an internal cursor to one session, job and grant.
// Restart invalidates them. This is not a persistence or same-user sandbox.
internal sealed class McpCursorProtector : IDisposable
{
    private const int MaximumCursor = 32768;
    private readonly object gate = new();
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private bool disposed;

    internal string Protect(string cursor, McpRevisionRequest grant, string jobId)
    {
        Validate(grant, jobId);
        if (string.IsNullOrEmpty(cursor) || cursor.Length > MaximumCursor || cursor.Any(c => c > 127)) throw Invalid();
        var plain = Encoding.ASCII.GetBytes(cursor); var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length]; var tag = new byte[16]; var associated = Associated(grant, jobId);
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                using var aes = new AesGcm(key, tag.Length);
                aes.Encrypt(nonce, plain, cipher, tag, associated);
            }
            return Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(cipher); }
    }

    internal string Unprotect(string token, McpRevisionRequest grant, string jobId)
    {
        Validate(grant, jobId);
        if (string.IsNullOrEmpty(token) || token.Length > 43800) throw Invalid();
        byte[] envelope;
        try { envelope = Convert.FromBase64String(token); } catch (FormatException) { throw Invalid(); }
        if (envelope.Length is < 29 or > MaximumCursor + 28) throw Invalid();
        var plain = new byte[envelope.Length - 28]; var associated = Associated(grant, jobId);
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                using var aes = new AesGcm(key, 16);
                try { aes.Decrypt(envelope.AsSpan(0, 12), envelope.AsSpan(28), envelope.AsSpan(12, 16), plain, associated); }
                catch (CryptographicException) { throw Invalid(); }
            }
            if (plain.Any(b => b > 127)) throw Invalid();
            return Encoding.ASCII.GetString(plain);
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(envelope); }
    }

    private static byte[] Associated(McpRevisionRequest grant, string jobId) =>
        JsonSerializer.SerializeToUtf8Bytes(new { grant.ConnectionId, grant.Revision, grant.ScopeId, JobId = jobId }, Protocol.Json);
    private static void Validate(McpRevisionRequest grant, string jobId)
    {
        if (grant is null || !McpIdentity.IsValid(grant.ConnectionId) || !McpIdentity.IsValid(jobId) || grant.Revision < 0 || grant.ScopeId == Guid.Empty)
            throw Invalid();
    }
    private static InvalidDataException Invalid() => new("结果翻页位置无效或授权已变化。");
    public void Dispose() { lock (gate) { if (disposed) return; disposed = true; CryptographicOperations.ZeroMemory(key); } }
}
