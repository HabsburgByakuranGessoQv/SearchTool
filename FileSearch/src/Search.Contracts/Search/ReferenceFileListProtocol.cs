using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

public sealed record FileListOuterOptions([property: JsonRequired] int? LegacyLineLength,
    [property: JsonRequired] int? LegacyDefaultNearGap, [property: JsonRequired] int? LegacyLikeProfile)
{
    public void Validate(bool wildcards)
    {
        if (!LegacyWordPatternContract.IsValidLineLength(LegacyLineLength) || LegacyLineLength is not null && !wildcards ||
            !NearConditionContract.IsValidLegacyDefault(LegacyDefaultNearGap, false) || LegacyLikeProfile is < 0 or > 2)
            throw new ArgumentException("组合条件的旧版匹配设置无效。");
    }
}

public sealed record FileListDiscoveryRequest([property: JsonRequired] string Expression, [property: JsonRequired] bool Wildcards)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LegacyPaths { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FileListOuterOptions? OuterOptions { get; init; }
}
public sealed record FileListSourceSelection([property: JsonRequired] WordListReference Reference,
    [property: JsonRequired] bool Wildcards, [property: JsonRequired] bool RequireAll, [property: JsonRequired] bool NormalizeQuotes)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? LegacyLineLength { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? LegacyDefaultNearGap { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? LegacyLikeProfile { get; init; }
}
public sealed record FileListPrepareRequest([property: JsonRequired] string Expression, [property: JsonRequired] bool Wildcards,
    [property: JsonRequired] FileListSourceSelection[] Sources)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool LegacyPaths { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FileListOuterOptions? OuterOptions { get; init; }
}
public sealed record FileListSnapshotRequest([property: JsonRequired] string Snapshot);
public sealed record FileListRevisionRequest([property: JsonRequired] string Snapshot, [property: JsonRequired] string ExpectedSha256,
    [property: JsonRequired] string Expression, [property: JsonRequired] bool Wildcards)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FileListSourceSelection[]? Sources { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool ChangeOuterOptions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FileListOuterOptions? OuterOptions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AdditionalSnapshot { get; init; }
}
public sealed record FileListSnapshotView([property: JsonRequired] string Sha256, [property: JsonRequired] string Expression,
    [property: JsonRequired] bool Wildcards, [property: JsonRequired] FileListSourceSelection[] Sources)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExactPaths { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FileListOuterOptions? OuterOptions { get; init; }
}

public static class ReferenceFileListProtocol
{
    private static readonly JsonSerializerOptions Json = new(Protocol.Json)
    { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, NumberHandling = JsonNumberHandling.Strict };
    public static bool IsCommand(string command) => command is "fileListDiscover" or "fileListPrepare" or "fileListInspect" or "fileListRevise";
    public static bool Mentions(JsonElement value) => value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Any(field =>
        field.Name.Equals("command", StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind == JsonValueKind.String && IsCommand(field.Value.GetString()!));
    public static RpcRequest ReadRequest(JsonElement value)
    {
        Shape(value, Protocol.MaxFrameBytes);
        if (value.ValueKind != JsonValueKind.Object || !value.EnumerateObject().Select(field => field.Name).Order().SequenceEqual(
            new[] { "command", "payload", "protocolVersion", "requestId" }.Order())) throw Invalid();
        var request = value.Deserialize<RpcRequest>(Json) ?? throw Invalid();
        if (!IsCommand(request.Command) || request.ProtocolVersion != Protocol.Version || string.IsNullOrWhiteSpace(request.RequestId) ||
            request.RequestId.Length > 128 || request.RequestId.Any(char.IsControl)) throw Invalid();
        switch (request.Command)
        {
            case "fileListDiscover": _ = ReadDiscovery(request.Payload); break;
            case "fileListPrepare": _ = ReadPreparation(request.Payload); break;
            case "fileListInspect": _ = ReadSnapshot(request.Payload); break;
            case "fileListRevise": _ = ReadRevision(request.Payload); break;
        }
        return request;
    }
    public static FileListSnapshotRequest ReadSnapshot(JsonElement value)
    {
        Shape(value, Protocol.MaxFrameBytes);
        var request = value.Deserialize<FileListSnapshotRequest>(Json) ?? throw Invalid();
        _ = ReferenceFileListSourceContract.Read(new() { BodyFileListSnapshot = request.Snapshot });
        if (request.Snapshot is null) throw Invalid();
        return request;
    }
    public static FileListRevisionRequest ReadRevision(JsonElement value)
    {
        Shape(value, Protocol.MaxFrameBytes);
        var request = value.Deserialize<FileListRevisionRequest>(Json) ?? throw Invalid();
        var bytes = ReferenceFileListSourceContract.Read(new() { BodyFileListSnapshot = request.Snapshot }) ?? throw Invalid();
        if (request.ExpectedSha256 != Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))) throw Invalid();
        if (request.AdditionalSnapshot is not null)
            _ = ReferenceFileListSourceContract.Read(new() { BodyFileListSnapshot = request.AdditionalSnapshot }) ?? throw Invalid();
        Expression(request.Expression);
        if (!request.ChangeOuterOptions && request.OuterOptions is not null) throw Invalid();
        request.OuterOptions?.Validate(request.Wildcards);
        if (request.Sources is not null)
        {
            var prepared = ReadPreparation(JsonSerializer.SerializeToElement(
                new FileListPrepareRequest(request.Expression, request.Wildcards, request.Sources), Protocol.Json));
            request = request with { Sources = prepared.Sources };
        }
        return request;
    }
    public static FileListSnapshotView ReadView(JsonElement value)
    {
        Shape(value, Protocol.MaxFrameBytes);
        var view = value.Deserialize<FileListSnapshotView>(Json) ?? throw Invalid();
        if (view.Sha256 is not { Length: 64 } || !view.Sha256.All(Uri.IsHexDigit)) throw Invalid();
        view.OuterOptions?.Validate(view.Wildcards);
        var prepared = ReadPreparation(JsonSerializer.SerializeToElement(new FileListPrepareRequest(view.Expression, view.Wildcards, view.Sources), Protocol.Json));
        return view with { Sources = prepared.Sources };
    }
    public static FileListDiscoveryRequest ReadDiscovery(JsonElement value)
    {
        Shape(value);
        var request = value.Deserialize<FileListDiscoveryRequest>(Json) ?? throw Invalid();
        Expression(request.Expression); request.OuterOptions?.Validate(request.Wildcards); return request;
    }
    public static FileListPrepareRequest ReadPreparation(JsonElement value)
    {
        Shape(value);
        var request = value.Deserialize<FileListPrepareRequest>(Json) ?? throw Invalid();
        Expression(request.Expression); request.OuterOptions?.Validate(request.Wildcards);
        if (request.Sources is not { Length: > 0 and <= 16 } || request.Sources.Any(source => source is null)) throw Invalid();
        if (request.Sources.Any(source => !LegacyWordPatternContract.IsValidLineLength(source.LegacyLineLength) ||
            source.LegacyLineLength is not null && !source.Wildcards ||
            !NearConditionContract.IsValidLegacyDefault(source.LegacyDefaultNearGap, false) || source.LegacyLikeProfile is < 0 or > 2)) throw Invalid();
        var sources = request.Sources.Select(source => source with { Reference = WordListContract.CopyReference(source.Reference) }).ToArray();
        var comparer = request.LegacyPaths ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (sources.Select(source => WordListContract.SourcePathKey(source.Reference.Path)).Distinct(comparer).Count() != sources.Length) throw Invalid();
        return request with { Sources = sources };
    }
    private static void Expression(string value)
    {
        if (value is not { Length: > 0 and <= 4096 } || !PreviewLayoutContract.WellFormed(value)) throw Invalid();
    }
    private static void Shape(JsonElement value, int maximum = 256 * 1024)
    {
        if (Encoding.UTF8.GetByteCount(value.GetRawText()) > maximum) throw Invalid();
        Visit(value, 0);
        static void Visit(JsonElement item, int depth)
        {
            if (depth > 6) throw Invalid();
            if (item.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in item.EnumerateObject())
                {
                    if (property.Name.Length > 32 || !names.Add(property.Name) || names.Count > 8) throw Invalid();
                    Visit(property.Value, depth + 1);
                }
            }
            else if (item.ValueKind == JsonValueKind.Array)
            {
                if (item.GetArrayLength() > 16) throw Invalid();
                foreach (var child in item.EnumerateArray()) Visit(child, depth + 1);
            }
        }
    }
    private static ArgumentException Invalid() => new("FILELIST 请求缺失、重复或超过限制。");
}
