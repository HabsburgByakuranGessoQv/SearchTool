using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Search.Infrastructure.Reading;

internal static class XpsReadProtocol
{
    private static readonly Regex Location = new(@"\AXPS / 第 ([1-9][0-9]{0,2}) 页 / 字形片段 ([1-9][0-9]{0,4})\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    internal static bool IsExtension(string extension) => extension.Equals(".xps", StringComparison.OrdinalIgnoreCase);
    internal static string? Describe(JsonElement root, string extension)
    {
        var declared = root.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String &&
            scope.GetString() == "xpsStoredGlyphs";
        if (!IsExtension(extension))
        {
            if (declared) throw new InvalidDataException("XPS 字形来源无效。");
            return null;
        }
        if (!declared) throw new InvalidDataException("XPS 读取范围无法确认。");
        var lastPage = 0; var lastGlyph = 0;
        foreach (var block in root.GetProperty("blocks").EnumerateArray())
        {
            if (!block.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != "xpsGlyphs" ||
                !block.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("XPS 字形位置无效。");
            var label = location.GetString();
            var match = label is { Length: <= 80 } ? Location.Match(label) : Match.Empty;
            if (!match.Success) throw new InvalidDataException("XPS 字形位置无效。");
            var page = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var glyph = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (page > 512 || glyph > 10000 || page < lastPage || page == lastPage && glyph <= lastGlyph)
                throw new InvalidDataException("XPS 字形顺序无法确认。");
            lastPage = page; lastGlyph = glyph;
        }
        var limited = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "partial";
        return "已读取 XPS 2005 页面中保存的 Unicode 字形字符串；字形片段分别查找，不推断跨片段词句或视觉顺序，字体映射、图片、路径图形和资源文字尚未检查" +
            (limited ? "；包结构或文字超过本次读取限额" : "");
    }
}
