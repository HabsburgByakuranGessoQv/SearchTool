using System.Text.Json;
using Search.Contracts;

namespace Search.Application;

// Parsing a snapshot never grants access. Loading and reauthorizing are separate operations.
internal static class McpGrantSnapshot
{
    internal const int MaxBytes = 256 * 1024;
    internal sealed record Entry(string ConnectionId, string[] JobIds);

    internal static byte[] Serialize(Entry[] entries)
    {
        if (entries is null || entries.Length > 32 || entries.Any(entry => entry is null ||
            !McpIdentity.IsValid(entry.ConnectionId) || entry.JobIds is null ||
            entry.JobIds.Length > 1000 || entry.JobIds.Any(job => !McpIdentity.IsValid(job))))
            throw new InvalidDataException("AI 授权记录无法确认。");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, connections = entries },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        // Apply the same strict contract to both directions before any caller can write bytes.
        Parse(bytes);
        return bytes;
    }

    internal static Entry[] Parse(ReadOnlyMemory<byte> data)
    {
        if (data.Length > MaxBytes) throw new InvalidDataException("AI 授权记录过大。");
        try
        {
            using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 5 });
            var root = Properties(document.RootElement, "version", "connections");
            if (root["version"].ValueKind != JsonValueKind.Number ||
                !root["version"].TryGetInt32(out var version) || version != 1 ||
                root["connections"].ValueKind != JsonValueKind.Array || root["connections"].GetArrayLength() > 32)
                throw new InvalidDataException("AI 授权记录无法确认。");
            var entries = new List<Entry>();
            var connections = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in root["connections"].EnumerateArray())
            {
                var values = Properties(item, "connectionId", "jobIds");
                var connection = Identifier(values["connectionId"]);
                if (!connections.Add(connection) || values["jobIds"].ValueKind != JsonValueKind.Array ||
                    values["jobIds"].GetArrayLength() > 1000) throw new InvalidDataException("AI 授权记录无法确认。");
                var jobs = new HashSet<string>(StringComparer.Ordinal);
                foreach (var job in values["jobIds"].EnumerateArray())
                    if (!jobs.Add(Identifier(job))) throw new InvalidDataException("AI 授权记录无法确认。");
                entries.Add(new(connection, jobs.ToArray()));
            }
            return entries.ToArray();
        }
        catch (JsonException error) { throw new InvalidDataException("AI 授权记录无法确认。", error); }
    }

    private static Dictionary<string, JsonElement> Properties(JsonElement element, params string[] expected)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("AI 授权记录无法确认。");
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!expected.Contains(property.Name, StringComparer.Ordinal) || !values.TryAdd(property.Name, property.Value))
                throw new InvalidDataException("AI 授权记录无法确认。");
        if (values.Count != expected.Length) throw new InvalidDataException("AI 授权记录无法确认。");
        return values;
    }

    private static string Identifier(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String || element.GetString() is not { } value ||
            !McpIdentity.IsValid(value))
            throw new InvalidDataException("AI 授权记录无法确认。");
        return value;
    }
}
