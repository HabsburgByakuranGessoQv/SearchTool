using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Search.Contracts;

namespace Search.Infrastructure.Indexing;

// A small authenticated commit receipt binds an immutable encrypted generation
// to its predecessor. An unreceipted payload is never selected as current.
internal sealed record IndexCommitReceipt(string IndexId, string GenerationId, int Sequence,
    string? PreviousReceiptHash, string PayloadHash, long PayloadBytes, string? CommandFingerprint = null)
{
    internal const int PlainBytes = 182;
    private const int LegacyPlainBytes = 149;
    internal const int MaximumBytes = PlainBytes + 64 * 1024;
    private static ReadOnlySpan<byte> Magic => "FSBICM02"u8;
    private static ReadOnlySpan<byte> LegacyMagic => "FSBICM01"u8;

    internal byte[] Protect(CancellationToken token)
    {
        Validate();
        token.ThrowIfCancellationRequested();
        var plain = new byte[PlainBytes];
        try
        {
            Magic.CopyTo(plain);
            Encoding.ASCII.GetBytes(IndexId, plain.AsSpan(8, 32));
            Encoding.ASCII.GetBytes(GenerationId, plain.AsSpan(40, 32));
            BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(72, 4), Sequence);
            plain[76] = PreviousReceiptHash is null ? (byte)0 : (byte)1;
            if (PreviousReceiptHash is not null) Convert.FromHexString(PreviousReceiptHash).CopyTo(plain, 77);
            Convert.FromHexString(PayloadHash).CopyTo(plain, 109);
            BinaryPrimitives.WriteInt64LittleEndian(plain.AsSpan(141, 8), PayloadBytes);
            plain[149] = CommandFingerprint is null ? (byte)0 : (byte)1;
            if (CommandFingerprint is not null) Convert.FromHexString(CommandFingerprint).CopyTo(plain, 150);
            var bytes = IndexRecordProtection.Transform(plain, IndexProtectedRecord.Receipt, protect: true);
            try { token.ThrowIfCancellationRequested(); return bytes; }
            catch { CryptographicOperations.ZeroMemory(bytes); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static IndexCommitReceipt Unprotect(byte[] bytes, string expectedIndex, string expectedGeneration, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (!BodyIndexDefinitionContract.Id(expectedIndex) || !BodyIndexDefinitionContract.Id(expectedGeneration) ||
            bytes.Length is < 1 or > MaximumBytes) throw Invalid();
        token.ThrowIfCancellationRequested();
        var plain = IndexRecordProtection.Transform(bytes, IndexProtectedRecord.Receipt, protect: false);
        try
        {
            token.ThrowIfCancellationRequested();
            var legacy = plain.Length == LegacyPlainBytes && plain.AsSpan(0, 8).SequenceEqual(LegacyMagic);
            if (!legacy && (plain.Length != PlainBytes || !plain.AsSpan(0, 8).SequenceEqual(Magic))) throw Invalid();
            if (plain[76] > 1 || !legacy && plain[149] > 1) throw Invalid();
            string? command = null;
            if (!legacy)
            {
                if (plain[149] == 1) command = Convert.ToHexString(plain.AsSpan(150, 32));
                else if (plain.AsSpan(150, 32).IndexOfAnyExcept((byte)0) >= 0) throw Invalid();
            }
            var hasPrevious = plain[76] == 1;
            if (!hasPrevious && plain.AsSpan(77, 32).IndexOfAnyExcept((byte)0) >= 0) throw Invalid();
            var record = new IndexCommitReceipt(Encoding.ASCII.GetString(plain, 8, 32), Encoding.ASCII.GetString(plain, 40, 32),
                BinaryPrimitives.ReadInt32LittleEndian(plain.AsSpan(72, 4)),
                hasPrevious ? Convert.ToHexString(plain.AsSpan(77, 32)) : null,
                Convert.ToHexString(plain.AsSpan(109, 32)), BinaryPrimitives.ReadInt64LittleEndian(plain.AsSpan(141, 8)), command);
            record.Validate();
            if (record.IndexId != expectedIndex || record.GenerationId != expectedGeneration) throw Invalid();
            return record;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private void Validate()
    {
        if (!BodyIndexDefinitionContract.Id(IndexId) || !BodyIndexDefinitionContract.Id(GenerationId) ||
            Sequence is < 1 or > 1_000_000 || (Sequence == 1) != (PreviousReceiptHash is null) ||
            PreviousReceiptHash is not null && !Hash(PreviousReceiptHash) || !Hash(PayloadHash) ||
            CommandFingerprint is not null && !Hash(CommandFingerprint) ||
            PayloadBytes is < 1 or > IndexGenerationProtection.MaximumBytes) throw Invalid();
    }

    internal static bool Hash(string value) => value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static InvalidDataException Invalid() => new("正文索引提交记录无效，原文件已保留。");
}
