using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BodyIndexSelectionCommand
{
    [JsonRequired] public string CommandId { get; init; } = "";
    [JsonRequired] public string[] IndexIds { get; init; } = [];
}

public static class BodyIndexSelectionContract
{
    public const int MaximumIndexes = 8;
    public static BodyIndexSelectionCommand Copy(BodyIndexSelectionCommand value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!BodyIndexDefinitionContract.Id(value.CommandId) || value.IndexIds is not { Length: > 0 and <= MaximumIndexes } ||
            value.IndexIds.Any(id => !BodyIndexDefinitionContract.Id(id)) ||
            value.IndexIds.Distinct(StringComparer.Ordinal).Count() != value.IndexIds.Length)
            throw new ArgumentException("请选择一至八个不同的本机索引。");
        return value with { IndexIds = value.IndexIds.Order(StringComparer.Ordinal).ToArray() };
    }
    public static BodyIndexSelectionCommand Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("索引组合命令无效。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (property.Name is not ("commandId" or "indexIds") || !seen.Add(property.Name))
                throw new ArgumentException("索引组合命令包含未知或重复字段。");
        if (seen.Count != 2) throw new ArgumentException("索引组合命令缺少必要字段。");
        return Copy(value.Deserialize<BodyIndexSelectionCommand>(Protocol.Json) ?? throw new ArgumentException("索引组合命令无效。"));
    }
    public static string[] SelectedIds(BodyIndexStatus state) =>
        state.SelectedIndexIds is { } ids ? ids.ToArray() : state.SelectedIndexId is { } id ? [id] : [];
}

