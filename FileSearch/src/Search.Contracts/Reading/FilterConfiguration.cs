using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FilterModuleConfiguration(
    [property: JsonRequired] string Extension, [property: JsonRequired] string ModulePath,
    [property: JsonRequired] string ModuleSha256, [property: JsonRequired] Guid FilterClass,
    [property: JsonRequired] string Architecture);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FilterConfigurationChange(
    [property: JsonRequired] string? ExpectedStamp, [property: JsonRequired] long ExpectedRevision,
    [property: JsonRequired] bool Enabled, [property: JsonRequired] FilterModuleConfiguration[] Modules,
    [property: JsonRequired] string ReviewedDigest);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FilterConfigurationState(
    [property: JsonRequired] bool Available, [property: JsonRequired] bool RuntimeEnabled,
    [property: JsonRequired] long RuntimeRevision, [property: JsonRequired] string? SavedStamp,
    [property: JsonRequired] bool SavedEnabled, [property: JsonRequired] FilterModuleConfiguration[] Modules,
    [property: JsonRequired] string Notice);

public static class FilterConfigurationContract
{
    public static bool Available => false;
    public const int MaximumBytes = 256 * 1024;
    public static bool IsCommand(string command) => command is "filterConfigurationState" or "filterConfigurationApply" or "filterConfigurationObserve";
    public static bool Mentions(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Any(field => field.Name.Equals("command", StringComparison.OrdinalIgnoreCase) &&
            field.Value.ValueKind == JsonValueKind.String && IsCommand(field.Value.GetString()!));
    public static RpcRequest ReadRequest(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(value.GetRawText()) > MaximumBytes + 1024)
            throw new ArgumentException("IFilter请求信封无效。");
        var fields = value.EnumerateObject().Select(field => field.Name).ToArray();
        if (fields.Length != 4 || !fields.Order().SequenceEqual(new[] { "command", "payload", "protocolVersion", "requestId" }.Order()))
            throw new ArgumentException("IFilter请求字段无效或重复。");
        var request = value.Deserialize<RpcRequest>(new JsonSerializerOptions(Protocol.Json)
        { PropertyNameCaseInsensitive = false, NumberHandling = JsonNumberHandling.Strict })!;
        if (!IsCommand(request.Command) || request.ProtocolVersion != Protocol.Version ||
            string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > 128 || request.RequestId.Any(char.IsControl))
            throw new ArgumentException("IFilter请求身份无效。");
        if (request.Command == "filterConfigurationApply") _ = ReadChange(request.Payload);
        else if (request.Command == "filterConfigurationObserve") _ = ReadExtension(request.Payload);
        else DocumentParseCacheContract.Empty(request.Payload);
        return request;
    }
    public static string ReadExtension(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != 1 ||
            !value.TryGetProperty("extension", out var field) || field.ValueKind != JsonValueKind.String ||
            field.GetString() is not { Length: >= 2 and <= 17 } extension || extension[0] != '.' ||
            !extension.Skip(1).All(char.IsAsciiLetterOrDigit)) throw new ArgumentException("IFilter观察类型无效。");
        return extension.ToLowerInvariant();
    }
    public static FilterModuleConfiguration? ReadObservation(JsonElement value, string extension)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(value.GetRawText()) > MaximumBytes / 2)
            throw new ArgumentException("IFilter观察结果无效或超限。");
        Shape(value, 0);
        var module = value.Deserialize<FilterModuleConfiguration>(new JsonSerializerOptions(Protocol.Json)
        { PropertyNameCaseInsensitive = false }) ?? throw new ArgumentException("IFilter观察结果缺失。");
        ValidateModules([module]);
        if (!string.Equals(module.Extension, extension, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("IFilter观察类型不一致。");
        return module;
    }
    public static FilterConfigurationState ReadState(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(value.GetRawText()) > MaximumBytes)
            throw new ArgumentException("IFilter状态无效或超限。");
        Shape(value, 0);
        var state = value.Deserialize<FilterConfigurationState>(new JsonSerializerOptions(Protocol.Json)
        { PropertyNameCaseInsensitive = false, NumberHandling = JsonNumberHandling.Strict }) ?? throw new ArgumentException("IFilter状态缺失。");
        Validate(state); return state;
    }

    // The digest binds what was reviewed; it is not proof of user consent. The
    // caller must obtain explicit approval through the user-facing control flow.
    public static string ReviewDigest(bool enabled, FilterModuleConfiguration[] modules)
    {
        ValidateModules(modules);
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { format = 1, enabled, modules }, Protocol.Json)));
    }
    public static FilterConfigurationChange Freeze(FilterConfigurationChange value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Modules is null) throw new ArgumentException("IFilter模块清单缺失。");
        var copy = value with { Modules = value.Modules.ToArray() };
        ValidateModules(copy.Modules);
        if (copy.ExpectedRevision < 0 || copy.ExpectedStamp is { } stamp && !Hash(stamp) ||
            !Hash(copy.ReviewedDigest) || copy.ReviewedDigest != ReviewDigest(copy.Enabled, copy.Modules))
            throw new ArgumentException("IFilter变更与复核内容或当前版本不一致。");
        return copy;
    }
    public static FilterConfigurationChange ReadChange(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(value.GetRawText()) > MaximumBytes)
            throw new ArgumentException("IFilter配置请求无效或超限。");
        Shape(value, 0);
        return Freeze(value.Deserialize<FilterConfigurationChange>(new JsonSerializerOptions(Protocol.Json)
        { PropertyNameCaseInsensitive = false, NumberHandling = JsonNumberHandling.Strict }) ?? throw new ArgumentException("IFilter配置请求缺失。"));
    }
    public static void Validate(FilterConfigurationState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ValidateModules(state.Modules);
        if (state.RuntimeRevision < 0 || state.RuntimeEnabled && !state.Available ||
            state.SavedStamp is { } stamp && !Hash(stamp) ||
            string.IsNullOrWhiteSpace(state.Notice) || state.Notice.Length > 1024 || !PreviewLayoutContract.WellFormed(state.Notice))
            throw new ArgumentException("IFilter配置状态无效。");
    }
    public static void RequireAvailable(bool enabled)
    {
        if (enabled && !Available) throw new NotSupportedException("IFilter完整扫描和重开入口尚未闭合，不能启用执行；保存身份或配置不构成批准。");
    }
    private static void ValidateModules(FilterModuleConfiguration[] modules)
    {
        if (modules is null || modules.Length > 64) throw new ArgumentException("IFilter模块数量无效。");
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in modules)
        {
            if (module is null || module.Extension is not { Length: >= 2 and <= 17 } extension ||
                extension[0] != '.' || !extension.Skip(1).All(char.IsAsciiLetterOrDigit) || !extensions.Add(extension) ||
                module.ModulePath is not { Length: > 0 and <= 30000 } path || path.Any(char.IsControl) ||
                !PreviewLayoutContract.WellFormed(path) || !Hash(module.ModuleSha256) || module.FilterClass == Guid.Empty ||
                module.Architecture is not ("X86" or "X64"))
                throw new ArgumentException("IFilter模块身份无效。");
        }
        if (JsonSerializer.SerializeToUtf8Bytes(modules, Protocol.Json).Length > MaximumBytes / 2)
            throw new ArgumentException("IFilter模块内容超过预算。");
    }
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);
    private static void Shape(JsonElement value, int depth)
    {
        if (depth > 4) throw new ArgumentException("IFilter配置嵌套超限。");
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            {
                if (field.Name.Length > 32 || !names.Add(field.Name) || names.Count > 8)
                    throw new ArgumentException("IFilter配置字段重复或超限。");
                Shape(field.Value, depth + 1);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            if (value.GetArrayLength() > 64) throw new ArgumentException("IFilter配置数组超限。");
            foreach (var item in value.EnumerateArray()) Shape(item, depth + 1);
        }
    }
}
