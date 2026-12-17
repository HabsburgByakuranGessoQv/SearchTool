using System.Text.Json;

namespace Search.Contracts;

public sealed record RuleOrganizationInfo(string Group, string[] Tags, bool Enabled)
{
    public static RuleOrganizationInfo Default => new("", [], true);
    public RuleOrganizationInfo Copy() => new(Group, Tags.ToArray(), Enabled);
}

/// <summary>Validates the saved organization settings shared by the rule catalog and legacy import.</summary>
public static class RuleOrganizationContract
{
    public const int MaximumBytes = 256 * 1024;
    public const int MaximumRules = 1000;

    public static RuleOrganizationInfo Normalize(RuleOrganizationInfo value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Group is null || value.Tags is null || value.Tags.Length > 8)
            throw new ArgumentException("请检查分组和标记。");
        var group = value.Group.Trim();
        if (group.Length > 80 || group.Any(char.IsControl) || !PreviewLayoutContract.WellFormed(group))
            throw new ArgumentException("分组名称最多80个字符，不能换行或包含无效字符。");
        var tags = value.Tags.Select(tag => tag?.Trim() ?? throw new ArgumentException("请检查规则标记。")).ToArray();
        if (tags.Any(tag => tag.Length is 0 or > 64 || tag.Any(char.IsControl) || !PreviewLayoutContract.WellFormed(tag)) ||
            tags.Distinct(StringComparer.Ordinal).Count() != tags.Length)
            throw new ArgumentException("标记最多8项，每项1至64个字符，不能重复、换行或包含无效字符。");
        return new(group, tags, value.Enabled);
    }

    public static Dictionary<string, RuleOrganizationInfo> ReadLegacy(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is 0 or > MaximumBytes) throw new IOException("规则整理设置无法读取。");
        try
        {
            // The legacy stream reader accepts a UTF-8 BOM; the byte-memory overload does not.
            var content = bytes.ToArray().AsMemory();
            if (content.Length >= 3 && content.Span[0] == 0xef && content.Span[1] == 0xbb && content.Span[2] == 0xbf)
                content = content[3..];
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 6 });
            var root = document.RootElement;
            RequireObject(root);
            if (!root.TryGetProperty("rules", out var entries) || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() > MaximumRules)
                throw new IOException("规则整理设置无法读取。");
            var result = new Dictionary<string, RuleOrganizationInfo>(StringComparer.Ordinal);
            foreach (var entry in entries.EnumerateArray())
            {
                RequireObject(entry);
                if (!entry.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !entry.TryGetProperty("group", out var group) || group.ValueKind != JsonValueKind.String ||
                    !entry.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array || tags.GetArrayLength() > 8 ||
                    !entry.TryGetProperty("enabled", out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new IOException("规则整理设置无法读取。");
                var key = id.GetString()!;
                if (string.IsNullOrWhiteSpace(key) || key.Length > 256 || !PreviewLayoutContract.WellFormed(key)) throw new IOException("规则整理设置无法读取。");
                var labels = new List<string>();
                foreach (var tag in tags.EnumerateArray())
                {
                    if (tag.ValueKind != JsonValueKind.String) throw new IOException("规则标记无法读取。");
                    labels.Add(tag.GetString()!);
                }
                if (!result.TryAdd(key, Normalize(new(group.GetString()!, labels.ToArray(), enabled.GetBoolean()))))
                    throw new IOException("规则整理设置包含重复项目。");
            }
            return result;
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        { throw new IOException("规则整理设置无法读取。", error); }
    }

    private static void RequireObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            element.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != element.EnumerateObject().Count())
            throw new IOException("规则整理设置无法读取。");
    }
}
