using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BodyIndexSnapshotCopy(
    [property: JsonRequired] string IndexId, [property: JsonRequired] string GenerationId);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BodyIndexSnapshotUpload(
    [property: JsonRequired] string OperationId, [property: JsonRequired] long Length,
    [property: JsonRequired] BodyIndexSnapshotImport? Import);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BodyIndexSnapshotReady([property: JsonRequired] string OperationId, [property: JsonRequired] bool Ready);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BodyIndexSnapshotFrame(
    [property: JsonRequired] string OperationId, [property: JsonRequired] long Offset,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? Data = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ArchiveTransferReceipt? Receipt = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BodyIndexSnapshotUploadResult(
    [property: JsonRequired] string OperationId, [property: JsonRequired] BodyIndexSnapshotSummary Summary,
    [property: JsonRequired] BodyIndexOperationView? Operation, [property: JsonRequired] ArchiveTransferReceipt Transfer);

public static class BodyIndexSnapshotProtocol
{
    private static readonly JsonSerializerOptions Json = new(Protocol.Json)
    { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public static bool IsTransfer(string command) => command is "bodyIndexSnapshotCopy" or "bodyIndexSnapshotInspect" or "bodyIndexSnapshotImport";
    public static bool IsUpload(string command) => command is "bodyIndexSnapshotInspect" or "bodyIndexSnapshotImport";
    public static bool IsCommand(string command) => IsTransfer(command) || command == "bodyIndexSnapshotImportReceipt";

    public static T Read<T>(JsonElement value)
    {
        try
        {
            if (value.ValueKind != JsonValueKind.Object) throw Invalid();
            Unique(value);
            return value.Deserialize<T>(Json) ?? throw Invalid();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        { throw new InvalidDataException("索引快照交接信息无法识别。", error); }
    }
    public static RpcResponse ReadResponse(JsonElement value)
    {
        foreach (var field in new[] { "requestId", "ok", "payload" })
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(field, out _)) throw Invalid();
        return Read<RpcResponse>(value);
    }
    public static BodyIndexSnapshotUpload Copy(BodyIndexSnapshotUpload value)
    {
        if (value is null || !BodyIndexDefinitionContract.Id(value.OperationId) ||
            value.Length is < 45 or > BodyIndexSnapshotContract.MaximumBytes) throw Invalid();
        var import = value.Import is null ? null : BodyIndexSnapshotContract.Copy(value.Import);
        if (import is not null && import.CommandId != value.OperationId) throw Invalid();
        return value with { Import = import };
    }
    public static void Validate(BodyIndexSnapshotCopy value)
    {
        if (value is null || !BodyIndexDefinitionContract.Id(value.IndexId) || !BodyIndexDefinitionContract.Id(value.GenerationId)) throw Invalid();
    }
    public static void ValidateFrame(BodyIndexSnapshotFrame value, BodyIndexSnapshotUpload begin, long offset)
    {
        if (value is null || value.OperationId != begin.OperationId || value.Offset != offset || offset < 0 || offset > begin.Length ||
            (value.Data is null) == (value.Receipt is null) ||
            value.Data is { } data && (data.Length is < 1 or > ArchiveTransferContract.ChunkSize || data.Length > begin.Length - offset) ||
            value.Receipt is { } receipt && (receipt.Length != offset || offset != begin.Length || !Hash(receipt.Sha256))) throw Invalid();
    }
    public static void ValidateResult(BodyIndexSnapshotUploadResult value, BodyIndexSnapshotUpload begin, ArchiveTransferReceipt sent)
    {
        if (value is null || value.OperationId != begin.OperationId || value.Transfer is not { } transfer ||
            transfer.Length != begin.Length || transfer != sent || !Hash(transfer.Sha256)) throw Invalid();
        BodyIndexSnapshotContract.ValidateSummary(value.Summary);
        if (value.Summary.Bytes != transfer.Length || value.Summary.Sha256 != transfer.Sha256 ||
            begin.Import is null != (value.Operation is null)) throw Invalid();
        if (begin.Import is { } import)
        {
            BodyIndexProtocol.Validate(value.Operation!);
            if (import.SnapshotSha256 != transfer.Sha256 || value.Operation!.CommandId != import.CommandId ||
                value.Operation.IndexId != import.IndexId || value.Operation.Kind != BodyIndexOperationKind.ImportSnapshot) throw Invalid();
        }
    }
    private static bool Hash(string value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static void Unique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!seen.Add(property.Name)) throw Invalid();
                Unique(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var element in value.EnumerateArray()) Unique(element);
    }
    private static InvalidDataException Invalid() => new("索引快照交接身份、位置或完整回执无法确认。");
}

