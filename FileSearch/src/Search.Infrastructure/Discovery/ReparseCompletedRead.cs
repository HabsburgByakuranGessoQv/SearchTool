using System.Security.Cryptography;
using Search.Contracts;

namespace Search.Infrastructure.Discovery;

/// <summary>Owned bounded bytes, released only after source proof and clean worker exit.</summary>
internal sealed class ReparseCompletedRead : IDisposable
{
    internal const int MaximumBytes = 16 * 1024 * 1024;
    private byte[]? bytes;
    internal LinkedFileSource Source { get; }
    internal Search.Application.LinkedContentMetadata? Metadata { get; }
    internal ReadOnlyMemory<byte> Bytes => bytes ?? throw new ObjectDisposedException(nameof(ReparseCompletedRead));

    private ReparseCompletedRead(byte[] bytes, LinkedFileSource source, Search.Application.LinkedContentMetadata? metadata)
    { this.bytes = bytes; Source = source; Metadata = metadata; }

    // Ownership transfers only on success. Caller must clear its buffer on every failure.
    internal static ReparseCompletedRead Take(byte[] bytes, LinkedFileSource source, Search.Application.LinkedContentMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        LinkedFileSourceContract.Validate(source);
        metadata?.Validate();
        if (metadata is not null && metadata.Size != source.SourceBytes) throw new InvalidDataException("链接元数据大小与来源不符。");
        if (bytes.Length > MaximumBytes || bytes.LongLength != source.SourceBytes)
            throw new InvalidDataException("链接完整读取长度不符合已证明来源。");
        var digest = SHA256.HashData(bytes);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(source.SourceSha256)))
                throw new InvalidDataException("链接读取字节与来源摘要不一致，不能发布匹配结果。");
        }
        finally { CryptographicOperations.ZeroMemory(digest); }
        return new(bytes, source, metadata);
    }

    public void Dispose()
    {
        var owned = Interlocked.Exchange(ref bytes, null);
        if (owned is not null) CryptographicOperations.ZeroMemory(owned);
    }
}
