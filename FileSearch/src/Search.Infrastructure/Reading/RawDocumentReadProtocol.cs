using System.Text;
using System.Text.Json;
using Search.Contracts;

namespace Search.Infrastructure.Reading;

// Raw parts are literal stored markup, not extracted document paragraphs.
internal static class RawDocumentReadProtocol
{
    internal const string Scope = "rawDocumentParts";
    internal const string Prefix = "压缩文档原始部件 / ";
    internal const string Description = "已读取压缩文档中可确认的原始文字部件（含标记）；二进制、坏编码及其他部件未检查。此模式不使用正文索引，解析缓存与正文隔离。";
    internal static bool Supports(string extension) => extension.ToLowerInvariant() is
        ".docx" or ".docm" or ".dotx" or ".dotm" or ".xlsx" or ".xlsm" or ".xltx" or ".xltm" or ".xlsb" or ".pptx" or ".pptm" or ".potx" or ".potm" or ".ppsx" or ".ppsm" or
        ".odt" or ".ott" or ".ods" or ".odp" or ".epub" or ".xps" or ".vsdx";

    internal sealed record Content(string Text, List<(long Start, long End, string Label)> Positions);

    internal static bool Cacheable(ParsedDocument value)
    {
        if (value.Reason != Description || value.Alternatives.Count != 0 || value.AlternativeGroupsConfirmed || value.Segments.Count > 1000)
            return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in value.Segments)
        {
            if (!segment.Label.StartsWith(Prefix, StringComparison.Ordinal) || !ValidName(segment.Label[Prefix.Length..], names))
                return false;
        }
        return true;
    }

    private static bool ValidName(string name, HashSet<string> names) => name.Length is >= 1 and <= 4096 &&
        !name.Contains('\\') && !name.Contains('\0') && !name.Split('/').Any(part => part is "" or "." or "..") && names.Add(name) &&
        (name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase) ||
         name.EndsWith(".vml", StringComparison.OrdinalIgnoreCase) || name == "mimetype");

    internal static Content Read(JsonElement root)
    {
        if (root.GetProperty("scope").GetString() != Scope || root.GetProperty("status").GetString() != "partial" ||
            root.GetProperty("reason").GetString() is not ("RawDocumentPartsOnly" or "ContentLimitReached"))
            throw new InvalidDataException("原始部件读取回复不一致。");
        var text = new StringBuilder();
        var positions = new List<(long Start, long End, string Label)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var block in root.GetProperty("blocks").EnumerateArray())
        {
            var value = block.GetProperty("text").GetString();
            var label = block.GetProperty("location").GetString();
            if (block.GetProperty("kind").GetString() != "rawDocumentPart" || positions.Count >= 1000 ||
                value is not { Length: > 0 } || label is null || !label.StartsWith(Prefix, StringComparison.Ordinal) ||
                !PreviewLayoutContract.WellFormed(value) || !PreviewLayoutContract.WellFormed(label) ||
                text.Length + value.Length + 1 > 1_010_000)
                throw new InvalidDataException("原始部件文本或位置无效。");
            var name = label[Prefix.Length..];
            if (!ValidName(name, names))
                throw new InvalidDataException("原始部件身份无效。");
            var start = text.Length;
            text.Append(value).Append('\n');
            positions.Add((start, text.Length, label));
        }
        return new(text.ToString(), positions);
    }
}
