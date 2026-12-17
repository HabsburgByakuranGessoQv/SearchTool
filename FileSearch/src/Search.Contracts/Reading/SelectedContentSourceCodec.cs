using System.Text;
using System.Text.Json;

namespace Search.Contracts;

public static class SelectedContentSourceCodec
{
    public const int MaximumBytes = 4096;
    public static string Write(SelectedContentSource source)
    {
        SelectedContentSourceContract.ValidateIdentity(source);
        var text = JsonSerializer.Serialize(source, Protocol.Json);
        if (Encoding.UTF8.GetByteCount(text) > MaximumBytes) throw new ArgumentException("文字来源记录超过预算。");
        return text;
    }
    public static SelectedContentSource Read(string text)
    {
        if (text is null || Encoding.UTF8.GetByteCount(text) > MaximumBytes) throw new ArgumentException("文字来源记录超过预算。");
        using var parsed = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 3 });
        ValidateFields(parsed.RootElement);
        var source = parsed.RootElement.Deserialize<SelectedContentSource>(new JsonSerializerOptions(Protocol.Json)
        { PropertyNameCaseInsensitive = false }) ?? throw new JsonException("Missing source record.");
        SelectedContentSourceContract.ValidateIdentity(source);
        return source;
    }
    private static void ValidateFields(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid source record shape.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
        {
            if (!names.Add(field.Name)) throw new JsonException("Duplicate source record member.");
            if (field.Value.ValueKind == JsonValueKind.Object) ValidateFields(field.Value);
            else if (field.Value.ValueKind == JsonValueKind.Array) throw new JsonException("Invalid source record array.");
        }
    }
}
