using System.Text.Json;

namespace Search.Contracts;

public static class JointContentRejectionCodec
{
    public const int MaximumBytes = 128 * 1024;

    public static JointContentRejection Read(string json)
    {
        if (json is null || json.Length > MaximumBytes || System.Text.Encoding.UTF8.GetByteCount(json) > MaximumBytes)
            throw new InvalidDataException("联合拒绝证明超过容量。");
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            Inspect(document.RootElement);
            return JsonSerializer.Deserialize<JointContentRejection>(json, Protocol.Json)
                ?? throw new JsonException("Missing proof.");
        }
        catch (JsonException error) { throw new InvalidDataException("联合拒绝证明格式无效。", error); }
    }

    public static string Write(JointContentRejection proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        if (proof.Converted?.Rules is not { Length: >= 1 and <= 64 } ||
            proof.Raw?.Rules is not { Length: >= 1 and <= 64 } ||
            proof.Path is not { Length: >= 1 and <= 32768 } ||
            proof.JobId is not { Length: >= 1 and <= 256 } || proof.ItemId is not { Length: >= 1 and <= 256 } ||
            proof.RequestIdentity is not { Length: <= 128 } || proof.SourceHash is not { Length: 64 } ||
            proof.Converted.LayoutIdentity is not { Length: 67 } || proof.Raw.LayoutIdentity is not { Length: 67 } ||
            proof.Converted.Rules.Concat(proof.Raw.Rules).Any(rule => rule?.RuleId is not { Length: <= 256 }))
            throw new ArgumentException("联合拒绝证明字段超过容量。");
        var json = JsonSerializer.Serialize(proof, Protocol.Json);
        _ = Read(json);
        return json;
    }

    public static JointContentRejection? Copy(JointContentRejection? proof) => proof is null ? null : Read(Write(proof));

    private static void Inspect(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in node.EnumerateObject())
            {
                if (!names.Add(field.Name)) throw new JsonException("Duplicate proof field.");
                Inspect(field.Value);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            if (node.GetArrayLength() > 64) throw new JsonException("Too many proof rules.");
            foreach (var value in node.EnumerateArray()) Inspect(value);
        }
    }
}
