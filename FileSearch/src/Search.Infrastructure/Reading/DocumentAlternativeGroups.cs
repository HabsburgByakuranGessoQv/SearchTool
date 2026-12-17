using System.Text.Json;
using Search.Application;

namespace Search.Infrastructure.Reading;

// Only the worker can assert the association; the last display range may be a confirmed prefix.
internal sealed class DocumentAlternativeGroups(bool isXlsx, bool partial)
{
    private readonly List<ContentAlternativeGroup> groups = [];
    private int? pending;
    private string? rawText;
    private bool partialSeen;

    internal void Add(JsonElement block, int index)
    {
        if (partialSeen) throw new InvalidDataException("截断后的文档内容无效。");
        var groupCount = 0; var roleCount = 0; var kindCount = 0; var textCount = 0; var partialCount = 0;
        foreach (var property in block.EnumerateObject())
        {
            if (property.NameEquals("alternativeGroup")) groupCount++;
            if (property.NameEquals("alternativeRole")) roleCount++;
            if (property.NameEquals("kind")) kindCount++;
            if (property.NameEquals("text")) textCount++;
            if (property.NameEquals("alternativePartial")) partialCount++;
        }
        if (groupCount == 0 && roleCount == 0 && partialCount == 0)
        {
            if (pending is not null) throw new InvalidDataException("文档内容关联不完整。");
            return;
        }
        if (!isXlsx || groupCount != 1 || roleCount != 1 || kindCount != 1 || textCount != 1 ||
            !block.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != "cachedValue" ||
            !block.TryGetProperty("text", out var content) || content.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(content.GetString()) ||
            !block.GetProperty("alternativeGroup").TryGetInt32(out var group) || group < 0 ||
            block.GetProperty("alternativeRole").ValueKind != JsonValueKind.String || partialCount > 1 ||
            partialCount == 1 && (!partial || block.GetProperty("alternativePartial").ValueKind != JsonValueKind.True))
            throw new InvalidDataException("文档内容关联无效。");
        var role = block.GetProperty("alternativeRole").GetString();
        if (role == "raw" && pending is null && group == index && partialCount == 0)
        { pending = index; rawText = content.GetString(); return; }
        if (role == "display" && pending is { } raw && group == raw && index == raw + 1 &&
            (partialCount == 1 || !string.Equals(rawText, content.GetString(), StringComparison.Ordinal)))
        { groups.Add(new(raw, index)); pending = null; rawText = null; partialSeen = partialCount == 1; return; }
        throw new InvalidDataException("文档内容关联无效。");
    }

    internal IReadOnlyList<ContentAlternativeGroup> Finish()
    {
        if (pending is not null) throw new InvalidDataException("文档内容关联不完整。");
        return Array.AsReadOnly(groups.ToArray());
    }
}
