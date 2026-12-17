using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BodyIndexRenewalCommand
{
    [JsonRequired] public string CommandId { get; init; } = "";
    [JsonRequired] public string SourceIndexId { get; init; } = "";
    [JsonRequired] public string SourceGenerationId { get; init; } = "";
    [JsonRequired] public string IndexId { get; init; } = "";
    [JsonRequired] public string Name { get; init; } = "";
}

// Maintenance preserves the original journal and writes a separately identified
// working copy. It does not delete files, claim reclaimed disk space or activate it.
public static class BodyIndexRenewalContract
{
    public static BodyIndexRenewalCommand Copy(BodyIndexRenewalCommand value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!BodyIndexDefinitionContract.Id(value.CommandId) || !BodyIndexDefinitionContract.Id(value.SourceIndexId) ||
            !BodyIndexDefinitionContract.Id(value.SourceGenerationId) || !BodyIndexDefinitionContract.Id(value.IndexId) ||
            value.SourceIndexId == value.IndexId || value.CommandId == value.SourceGenerationId ||
            string.IsNullOrWhiteSpace(value.Name) || value.Name.Length > 128 ||
            !PreviewLayoutContract.WellFormed(value.Name) || value.Name.Any(char.IsControl))
            throw new ArgumentException("索引整理需要不同的新标识、明确原代次和有效名称。");
        return value with { };
    }
    public static BodyIndexRenewalCommand Read(JsonElement value)
    {
        string[] fields = ["commandId", "sourceIndexId", "sourceGenerationId", "indexId", "name"];
        if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("索引整理命令无效。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!fields.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw new ArgumentException("索引整理命令包含未知或重复字段。");
        if (seen.Count != fields.Length) throw new ArgumentException("索引整理命令缺少必要字段。");
        return Copy(value.Deserialize<BodyIndexRenewalCommand>(Protocol.Json) ?? throw new ArgumentException("索引整理命令无效。"));
    }
}

