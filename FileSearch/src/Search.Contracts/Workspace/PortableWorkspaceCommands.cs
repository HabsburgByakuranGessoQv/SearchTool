using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableWorkspaceFileStamp(
    [property: JsonRequired] uint Volume, [property: JsonRequired] ulong Identity,
    [property: JsonRequired] long Bytes, [property: JsonRequired] long LastWriteTime);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableSessionSummary(
    [property: JsonRequired] string JobId, [property: JsonRequired] DateTimeOffset Started,
    [property: JsonRequired] ResultScopeKind SelectionKind, [property: JsonRequired] long IncludedCount,
    [property: JsonRequired] bool IncludesHistory)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? AnnotationBoundary { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableWorkspaceEntry(
    [property: JsonRequired] string Id, [property: JsonRequired] PortableWorkspaceFileStamp? Stamp,
    [property: JsonRequired] string? Problem);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableWorkspaceImportReceipt(
    [property: JsonRequired] string Id, [property: JsonRequired] PortableWorkspaceReceipt Integrity,
    [property: JsonRequired] PortableSessionSummary[] Sessions);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableUploadBegin(
    [property: JsonRequired] string OperationId, [property: JsonRequired] long Length);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableWorkspaceCommand(
    [property: JsonRequired] string Id, [property: JsonRequired] PortableWorkspaceFileStamp? Stamp = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableUploadFrame(
    [property: JsonRequired] string OperationId, [property: JsonRequired] long Offset,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? Data = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ArchiveTransferReceipt? Receipt = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableUploadReceipt(
    [property: JsonRequired] PortableWorkspaceImportReceipt Saved,
    [property: JsonRequired] ArchiveTransferReceipt Transfer);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableUploadReady([property: JsonRequired] string OperationId, [property: JsonRequired] bool Ready);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableWorkspaceList([property: JsonRequired] PortableWorkspaceEntry[] Entries);

public static class PortableWorkspaceProtocol
{
    private static readonly JsonSerializerOptions Json = new(Protocol.Json)
    { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static bool IsCommand(string value) => value is "portableImport" or "portableImportReceipt" or "portableList" or "portableCopy" or "portableCreate" or "portableCreateAll" or "portableViewOpen" or "portableViewClose" or "portableViewSession" or "portableViewPage" or "portableViewRows" or "portableViewSelection" or "portableViewOrderedPage";
    public static T Read<T>(JsonElement value)
    {
        try
        {
            if (value.ValueKind != JsonValueKind.Object) throw Invalid();
            RejectDuplicates(value);
            return value.Deserialize<T>(Json) ?? throw Invalid();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        { throw new InvalidDataException("会话交接信息无法识别。", error); }
    }

    public static RpcRequest ReadRequest(JsonElement value)
    {
        var request = Read<RpcRequest>(value);
        Require(value, "command", "requestId", "payload");
        return request;
    }

    public static RpcResponse ReadResponse(JsonElement value)
    {
        var response = Read<RpcResponse>(value);
        Require(value, "requestId", "ok", "payload");
        return response;
    }

    private static void Require(JsonElement value, params string[] fields)
    { foreach (var field in fields) if (!value.TryGetProperty(field, out _)) throw Invalid(); }

    public static void Empty(JsonElement value)
    { if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any()) throw Invalid(); }

    public static void SavedId(string value)
    {
        if (!Guid.TryParseExact(value, "N", out var id) || id == Guid.Empty || id.ToString("N") != value) throw Invalid();
    }

    public static void Validate(PortableUploadBegin value)
    {
        ArgumentNullException.ThrowIfNull(value); SavedId(value.OperationId);
        if (value.Length <= 0 || value.Length > PortableWorkspaceContract.MaximumBytes) throw Invalid();
    }

    public static void Validate(PortableWorkspaceCommand value)
    {
        ArgumentNullException.ThrowIfNull(value); SavedId(value.Id);
        if (value.Stamp is { } stamp) ValidateStamp(stamp);
    }

    public static void ValidateFrame(PortableUploadFrame value, string operationId, long offset, long maximum)
    {
        if (value is null || value.OperationId != operationId || value.Offset != offset ||
            (value.Data is null) == (value.Receipt is null) || offset < 0 || maximum < offset ||
            value.Data is { } data && (data.Length is < 1 or > ArchiveTransferContract.ChunkSize || data.Length > maximum - offset) ||
            value.Receipt is { } receipt && (receipt.Length != offset || offset != maximum || !Hash(receipt.Sha256))) throw Invalid();
    }

    public static void ValidateReceipt(PortableWorkspaceImportReceipt value, string? expectedId = null)
    {
        if (value is null || value.Integrity is not { } integrity || value.Sessions is not { Length: > 0 and <= PortableWorkspaceContract.MaximumSessions })
            throw Invalid();
        SavedId(value.Id);
        PortableWorkspaceContract.ValidateHeader(integrity.Header);
        if (expectedId is not null && value.Id != expectedId || integrity.Sessions != integrity.Header.SessionCount ||
            integrity.Sessions != value.Sessions.Length || integrity.Records < 0 || integrity.Records > PortableWorkspaceContract.MaximumRecords ||
            integrity.IncludedResults < 0 || integrity.IncludedResults > integrity.Records ||
            integrity.Bytes <= 0 || integrity.Bytes > PortableWorkspaceContract.MaximumBytes || !Hash(integrity.Sha256))
            throw Invalid();
        var jobs = new HashSet<string>(StringComparer.Ordinal); long count = 0;
        foreach (var session in value.Sessions)
        {
            if (session is null || !PortableWorkspaceContract.Identifier(session.JobId) || !jobs.Add(session.JobId) ||
                session.Started == default || !Enum.IsDefined(session.SelectionKind) ||
                session.AnnotationBoundary is < 0 || integrity.Header.Format < 2 && session.AnnotationBoundary is not null ||
                session.IncludedCount < 0 || session.IncludedCount > PortableWorkspaceContract.MaximumRecords - count) throw Invalid();
            count += session.IncludedCount;
            PortableSearchHistory.ValidateTask(integrity.Header.SearchGroups, session.JobId, session.Started);
        }
        if (count != integrity.IncludedResults || !jobs.Contains(integrity.Header.ActiveJobId)) throw Invalid();
    }

    public static void ValidateList(PortableWorkspaceEntry[] entries)
    {
        if (entries is null || entries.Length > 512) throw Invalid();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry is null) throw Invalid();
            SavedId(entry.Id);
            if (!ids.Add(entry.Id) || (entry.Stamp is null) == (entry.Problem is null) ||
                entry.Problem is { } problem && (string.IsNullOrWhiteSpace(problem) || problem.Length > 256 ||
                    !PreviewLayoutContract.WellFormed(problem))) throw Invalid();
            if (entry.Stamp is { } stamp) ValidateStamp(stamp);
        }
    }

    public static void ValidateUploadReceipt(PortableUploadReceipt value, string operationId, ArchiveTransferReceipt uploaded)
    {
        if (uploaded is null || uploaded.Length <= 0 || uploaded.Length > PortableWorkspaceContract.MaximumBytes || !Hash(uploaded.Sha256) ||
            value is null || value.Transfer is null || value.Transfer.Length != uploaded.Length ||
            !Hash(value.Transfer.Sha256) || !string.Equals(value.Transfer.Sha256, uploaded.Sha256, StringComparison.OrdinalIgnoreCase)) throw Invalid();
        ValidateReceipt(value.Saved, operationId);
        if (value.Saved.Integrity.Bytes != uploaded.Length) throw Invalid();
    }

    private static void ValidateStamp(PortableWorkspaceFileStamp value)
    {
        if (value.Volume == 0 || value.Identity == 0 || value.Bytes < 0 ||
            value.Bytes > PortableWorkspaceContract.MaximumBytes || value.LastWriteTime < 0) throw Invalid();
    }
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static InvalidDataException Invalid() => new("会话交接身份、范围或回执无法确认。");
    private static void RejectDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw Invalid();
                RejectDuplicates(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicates(item);
        else if (value.ValueKind == JsonValueKind.String && !PreviewLayoutContract.WellFormed(value.GetString()!)) throw Invalid();
    }
}

