using System.Security.Cryptography;

namespace Search.Infrastructure.Discovery;

// Identity is a consistency expectation, not permission and not proof of unchanged bytes.
internal sealed record ReparseFileOrigin(ReparseFileIdentity Scope, ReparseFileIdentity Link,
    ReparseFileIdentity Directory, ReparseFileIdentity File, long Length, string RelativePath);

internal sealed record ReparseFileEvidence(ReparseFileOrigin Origin, string Sha256);

internal sealed class ReparseAuthorizedFile : IDisposable
{
    private readonly ReparseSourceLease file;
    private readonly Action verifyAuthorization;
    private readonly ReparseReadBudget budget;
    internal ReparseFileOrigin Origin { get; }
    internal Search.Application.LinkedContentMetadata CaptureMetadata()
    {
        verifyAuthorization(); var value = file.CaptureFileMetadata(); verifyAuthorization(); return value;
    }

    internal ReparseAuthorizedFile(ReparseSourceLease file, Action verifyAuthorization, ReparseFileOrigin origin, ReparseReadBudget budget)
    { this.file = file; this.verifyAuthorization = verifyAuthorization; Origin = origin; this.budget = budget; }

    internal byte[] Read(long offset, int count, CancellationToken token)
    {
        if (offset < 0 || offset > Origin.Length || count is < 1 or > 65536) throw new ArgumentOutOfRangeException();
        token.ThrowIfCancellationRequested();
        verifyAuthorization();
        budget.Charge((int)Math.Min(count, Origin.Length - offset), token);
        var bytes = file.ReadFile(offset, count, token);
        try
        {
            token.ThrowIfCancellationRequested(); verifyAuthorization();
            return bytes;
        }
        catch { Array.Clear(bytes); throw; }
    }

    internal ReparseFileEvidence CaptureEvidence(CancellationToken token)
    {
        if (Origin.Length is < 0 or > 1024L * 1024 * 1024)
            throw new IOException("来源超过完整摘要预算，不能生成完整来源证明。");
        verifyAuthorization(); file.Verify();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long offset = 0;
        do
        {
            var bytes = Read(offset, 65536, token);
            try
            {
                if (bytes.Length == 0 && offset < Origin.Length) throw new IOException("来源未完整读完。");
                hash.AppendData(bytes); offset += bytes.Length;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        } while (offset < Origin.Length);
        token.ThrowIfCancellationRequested(); verifyAuthorization(); file.Verify();
        return new(Origin, Convert.ToHexString(hash.GetHashAndReset()));
    }

    public void Dispose() => file.Dispose();
}
