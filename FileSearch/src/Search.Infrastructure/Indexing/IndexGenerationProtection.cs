using System.Security.Cryptography;
using Search.Application.Indexing;
using Search.Contracts;

namespace Search.Infrastructure.Indexing;

// Index-owned current-user protection; no credential storage, UI, network or
// filesystem access. Its purpose is independent of caches and saved workspaces.
internal static class IndexGenerationProtection
{
    internal const int MaximumBytes = IndexGenerationCodec.MaximumBytes + 64 * 1024;

    internal static byte[] Protect(BodyIndexDefinition definition, BodyIndexGeneration generation, CancellationToken token)
    {
        var plain = IndexGenerationCodec.Encode(definition, generation, token);
        try
        {
            token.ThrowIfCancellationRequested();
            var protectedBytes = IndexRecordProtection.Transform(plain, IndexProtectedRecord.Generation, protect: true);
            try { token.ThrowIfCancellationRequested(); return protectedBytes; }
            catch { CryptographicOperations.ZeroMemory(protectedBytes); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static IndexGenerationPayload Unprotect(byte[] bytes, string expectedIndex, string expectedGeneration, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is < 1 or > MaximumBytes || !BodyIndexDefinitionContract.Id(expectedIndex) ||
            !BodyIndexDefinitionContract.Id(expectedGeneration)) throw Invalid();
        token.ThrowIfCancellationRequested();
        var plain = IndexRecordProtection.Transform(bytes, IndexProtectedRecord.Generation, protect: false);
        try
        {
            token.ThrowIfCancellationRequested();
            var payload = IndexGenerationCodec.Decode(plain, token);
            if (payload.Generation.IndexId != expectedIndex || payload.Generation.GenerationId != expectedGeneration) throw Invalid();
            return payload;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static InvalidDataException Invalid() => new("本机索引记录无法验证或解密。");
}

