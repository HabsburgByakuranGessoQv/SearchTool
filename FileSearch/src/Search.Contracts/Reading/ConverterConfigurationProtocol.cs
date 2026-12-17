using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

public static class ConverterConfigurationProtocol
{
    private const int MaximumBytes = 256 * 1024;
    private static readonly JsonSerializerOptions Json = new(Protocol.Json)
    { PropertyNameCaseInsensitive = false, NumberHandling = JsonNumberHandling.Strict, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public static bool IsCommand(string command) => command is "converterConfigurationState" or "converterConfigurationApply";
    public static bool Mentions(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Any(field => field.Name.Equals("command", StringComparison.OrdinalIgnoreCase) &&
            field.Value.ValueKind == JsonValueKind.String && IsCommand(field.Value.GetString()!));
    public static RpcRequest ReadRequest(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(value.GetRawText()) > MaximumBytes + 1024)
            throw new ArgumentException("转换器请求信封无效或超限。");
        var fields = value.EnumerateObject().Select(field => field.Name).Order().ToArray();
        if (!fields.SequenceEqual(new[] { "command", "payload", "protocolVersion", "requestId" }.Order()))
            throw new ArgumentException("转换器请求信封字段无效或重复。");
        var request = value.Deserialize<RpcRequest>(Json) ?? throw new ArgumentException("转换器请求缺失。");
        if (!IsCommand(request.Command) || request.ProtocolVersion != Protocol.Version || string.IsNullOrWhiteSpace(request.RequestId) ||
            request.RequestId.Length > 128 || request.RequestId.Any(char.IsControl)) throw new ArgumentException("转换器请求身份无效。");
        if (request.Command == "converterConfigurationApply") _ = ReadReview(request.Payload);
        else DocumentParseCacheContract.Empty(request.Payload);
        return request;
    }
    public static ExternalConverterReview ReadReview(JsonElement value)
    {
        ValidateShape(value);
        return ExternalConverterReviewContract.Freeze(value.Deserialize<ExternalConverterReview>(Json)
            ?? throw new ArgumentException("转换器复核缺失。"));
    }
    public static ExternalConverterPlan[] ReadPlans(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || Encoding.UTF8.GetByteCount(value.GetRawText()) > 240 * 1024)
            throw new ArgumentException("转换器计划清单无效或超限。");
        Visit(value, 0);
        return ExternalConverterReviewContract.CopyPlans(value.Deserialize<ExternalConverterPlan[]>(Json)
            ?? throw new ArgumentException("转换器计划清单缺失。"));
    }
    public static ExternalConverterState ReadState(JsonElement value)
    {
        ValidateShape(value);
        var state = value.Deserialize<ExternalConverterState>(Json) ?? throw new ArgumentException("转换器状态缺失。");
        var plans = ExternalConverterReviewContract.CopyPlans(state.Plans);
        _ = ExternalConverterReviewContract.Freeze(new(state.SavedStamp, state.RuntimeRevision, false, plans,
            ExternalConverterReviewContract.Digest(false, plans)));
        if (state.RuntimeEnabled && !state.Available || string.IsNullOrWhiteSpace(state.Notice) ||
            state.Notice.Length > 1024 || !PreviewLayoutContract.WellFormed(state.Notice)) throw new ArgumentException("转换器运行状态无效。");
        return state with { Plans = plans };
    }
    private static void ValidateShape(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(value.GetRawText()) > MaximumBytes)
            throw new ArgumentException("转换器载荷无效或超限。");
        Visit(value, 0);
    }
    private static void Visit(JsonElement value, int depth)
    {
        if (depth > 6) throw new ArgumentException("转换器载荷嵌套超限。");
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            {
                if (field.Name.Length > 32 || !names.Add(field.Name) || names.Count > 8)
                    throw new ArgumentException("转换器载荷字段重复或超限。");
                Visit(field.Value, depth + 1);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            if (value.GetArrayLength() > 64) throw new ArgumentException("转换器载荷数组超限。");
            foreach (var item in value.EnumerateArray()) Visit(item, depth + 1);
        }
    }
}
