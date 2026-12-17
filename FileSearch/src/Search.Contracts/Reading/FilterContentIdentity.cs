using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FilterContentIdentity(
    [property: JsonRequired] int Format, [property: JsonRequired] int WorkerFormat,
    [property: JsonRequired] Guid FilterClass, [property: JsonRequired] string ModuleSha256,
    [property: JsonRequired] string Architecture, [property: JsonRequired] string Extension,
    [property: JsonRequired] string SourceSha256, [property: JsonRequired] long SourceBytes,
    [property: JsonRequired] string OutputSha256);

public static class FilterContentIdentityContract
{
    public static void Validate(FilterContentIdentity value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Format != 1 || value.WorkerFormat != FilterWorkerContract.Format ||
            value.FilterClass == Guid.Empty || !Hash(value.ModuleSha256) || !Hash(value.SourceSha256) || !Hash(value.OutputSha256) ||
            value.Architecture is not ("X86" or "X64") || value.SourceBytes is < 0 or > FilterWorkerContract.MaximumSourceBytes ||
            value.Extension is null || value.Extension.Length is < 2 or > 17 || value.Extension[0] != '.' ||
            !value.Extension.Skip(1).All(char.IsAsciiLetterOrDigit) || value.Extension != value.Extension.ToLowerInvariant())
            throw new ArgumentException("IFilter保存来源身份无效。");
    }
    // Bounded, strict encoding ready for storage adapters; does not modify a result
    // record, database or portable file until those adapters explicitly support it.
    public static byte[] Encode(FilterContentIdentity value)
    {
        Validate(value);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Protocol.Json);
        if (bytes.Length > 2048) throw new ArgumentException("IFilter来源身份超过预算。");
        return bytes;
    }
    public static FilterContentIdentity Decode(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 2 or > 2048) throw new ArgumentException("IFilter来源身份大小无效。");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("IFilter来源身份结构无效。");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in document.RootElement.EnumerateObject())
            if (!names.Add(field.Name)) throw new ArgumentException("IFilter来源身份字段重复。");
        var value = document.RootElement.Deserialize<FilterContentIdentity>(new JsonSerializerOptions(Protocol.Json)
        { PropertyNameCaseInsensitive = false }) ?? throw new ArgumentException("IFilter来源身份缺失。");
        Validate(value); return value;
    }
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);
}
