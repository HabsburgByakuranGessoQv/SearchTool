using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

public static class ScanComparisonProtocol
{
    public const string Command = "scanComparison";
    private static readonly JsonSerializerOptions Json = CreateJson();
    private static JsonSerializerOptions CreateJson()
    {
        var options = new JsonSerializerOptions(Protocol.Json) { PropertyNameCaseInsensitive = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, NumberHandling = JsonNumberHandling.Strict };
        options.Converters.Clear(); options.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)); return options;
    }
    public static bool Mentions(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Any(property => property.Name.Equals("command", StringComparison.OrdinalIgnoreCase) &&
            property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() == Command);
    public static RpcRequest ReadRequest(JsonElement value)
    {
        Fields(value, ["command", "requestId", "payload", "protocolVersion"]);
        var request = Decode<RpcRequest>(value);
        if (request.Command != Command || request.ProtocolVersion != Protocol.Version ||
            !ScanComparisonQueryContract.Id(request.RequestId) || request.RequestId.Length > 128) throw Invalid();
        _ = ReadQuery(request.Payload); return request;
    }
    public static ScanComparisonQuery ReadQuery(JsonElement value)
    {
        Fields(value, ["earlierJobId", "laterJobId", "earlierBoundary", "laterBoundary", "cursor", "change", "confirmedOnly", "pageSize"]);
        if (value.GetRawText().Length > 32768) throw Invalid();
        EnumField<ScanComparisonChange>(value.GetProperty("change"), nullable: true);
        return ScanComparisonQueryContract.Copy(Decode<ScanComparisonQuery>(value));
    }
    public static RpcResponse ReadResponse(JsonElement value, string requestId)
    {
        Fields(value, ["requestId", "ok", "payload", "errorCode", "error"], ["waitingForReadBudget", "readingProgress"]);
        var response = Decode<RpcResponse>(value);
        if (response.RequestId != requestId || response.WaitingForReadBudget && response.ReadingProgress) throw Invalid();
        if (response.WaitingForReadBudget || response.ReadingProgress)
        {
            if (!response.Ok || response.Payload.ValueKind != JsonValueKind.Null || response.Error is not null || response.ErrorCode is not null) throw Invalid();
        }
        else if (response.Ok ? response.Error is not null || response.ErrorCode is not null :
            response.Payload.ValueKind != JsonValueKind.False || response.ErrorCode is not { Length: > 0 and <= 64 } ||
            response.Error is not { Length: > 0 and <= 1024 } || !PreviewLayoutContract.WellFormed(response.Error)) throw Invalid();
        return response;
    }
    public static ScanComparisonPage ReadPage(JsonElement value, ScanComparisonQuery request, ScanComparisonContext? expected = null)
    {
        Fields(value, ["context", "rows", "nextCursor", "examinedPairs"]);
        var context = value.GetProperty("context"); Fields(context, ["earlier", "later"]);
        Stamp(context.GetProperty("earlier")); Stamp(context.GetProperty("later"));
        var rows = value.GetProperty("rows");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > ScanComparisonQueryContract.MaximumPageSize) throw Invalid();
        foreach (var row in rows.EnumerateArray())
        {
            Fields(row, ["earlier", "later", "decision"]);
            Observation(row.GetProperty("earlier")); Observation(row.GetProperty("later"));
            var decision = row.GetProperty("decision"); Fields(decision, ["change", "confirmed", "reasons"]);
            EnumField<ScanComparisonChange>(decision.GetProperty("change"));
            var reasons = decision.GetProperty("reasons");
            if (reasons.ValueKind != JsonValueKind.Array || reasons.GetArrayLength() > Enum.GetValues<ScanComparisonReason>().Length) throw Invalid();
            foreach (var reason in reasons.EnumerateArray()) EnumField<ScanComparisonReason>(reason);
        }
        return ScanComparisonDecisions.ValidatePage(Decode<ScanComparisonPage>(value), request, expected);
    }
    private static void Stamp(JsonElement value)
    {
        Fields(value, ["jobId", "boundary", "started", "finished", "status", "locationsHash", "conditionsHash"]);
        EnumField<JobStatus>(value.GetProperty("status"));
    }
    private static void Observation(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return;
        Fields(value, ["jobId", "itemId", "sequence", "path", "isDirectory", "match", "coverage", "reason", "provider",
            "sourceHash", "modified", "recheckedAt", "hasDeferredRead", "sourceRelation"], ["archiveMember", "mailAttachment"]);
        EnumField<MatchStatus>(value.GetProperty("match")); EnumField<ReadCoverage>(value.GetProperty("coverage"));
        EnumField<RecheckSourceRelation>(value.GetProperty("sourceRelation"), nullable: true);
        if (value.TryGetProperty("archiveMember", out var archive) && archive.ValueKind != JsonValueKind.Null)
            Fields(archive, ["containerPath", "containerSha256", "entryIndex", "entryName", "uncompressedSize"]);
        if (value.TryGetProperty("mailAttachment", out var mail) && mail.ValueKind != JsonValueKind.Null)
            Fields(mail, ["messagePath", "messageSha256", "partIndex", "name", "decodedSize"]);
    }
    private static void EnumField<T>(JsonElement value, bool nullable = false) where T : struct, Enum
    {
        if (nullable && value.ValueKind == JsonValueKind.Null) return;
        if (value.ValueKind != JsonValueKind.String || !Enum.TryParse<T>(value.GetString(), false, out var parsed) ||
            !Enum.IsDefined(parsed) || value.GetString() != parsed.ToString()) throw Invalid();
    }
    private static T Decode<T>(JsonElement value)
    {
        Unique(value, 0);
        try { return value.Deserialize<T>(Json) ?? throw Invalid(); }
        catch (Exception error) when (error is JsonException or NotSupportedException) { throw Invalid(error); }
    }
    private static void Fields(JsonElement value, string[] required, string[]? optional = null)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!names.Add(field.Name) || !required.Contains(field.Name, StringComparer.Ordinal) &&
                !(optional?.Contains(field.Name, StringComparer.Ordinal) ?? false)) throw Invalid();
        if (required.Any(name => !names.Contains(name))) throw Invalid();
    }
    private static void Unique(JsonElement value, int depth)
    {
        if (depth > 24) throw Invalid();
        if (value.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            { if (!seen.Add(property.Name)) throw Invalid(); Unique(property.Value, depth + 1); }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) Unique(item, depth + 1);
    }
    private static ArgumentException Invalid(Exception? inner = null) => new("扫描对照协议或返回内容无效。", inner);
}

