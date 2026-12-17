using System.Text.Json.Serialization;

namespace Search.Contracts;

public sealed record ArchiveTransferRequest(string JobId, string ItemId, long Sequence);
public sealed record ArchiveTransferReceipt(long Length, string Sha256);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ArchiveTransferFrame(long Offset,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? Data = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ArchiveTransferReceipt? Receipt = null);

public static class ArchiveTransferContract
{
    public const int ChunkSize = 65536;
    public const long MaximumBytes = 1024L * 1024 * 1024;
}
