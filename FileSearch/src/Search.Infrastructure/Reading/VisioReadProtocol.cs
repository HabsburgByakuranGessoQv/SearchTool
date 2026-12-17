using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Search.Infrastructure.Reading;

internal static class VisioReadProtocol
{
    private static readonly Regex Location = new(@"\AVSDX / 页面 ([1-9][0-9]{0,2}) / 图形 (0|[1-9][0-9]{0,9}) / 文本段 ([1-9][0-9]{0,4})\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    internal static bool IsExtension(string extension) => extension.Equals(".vsdx", StringComparison.OrdinalIgnoreCase);
    internal static string? Describe(JsonElement root, string extension)
    {
        var declared = root.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String &&
            scope.GetString() == "visioStoredShapeText";
        if (!IsExtension(extension))
        {
            if (declared) throw new InvalidDataException("Visio 文字来源无效。");
            return null;
        }
        if (!declared) throw new InvalidDataException("Visio 读取范围无法确认。");
        var lastPage = 0; var fragments = new Dictionary<(int Page, uint Shape), int>();
        foreach (var block in root.GetProperty("blocks").EnumerateArray())
        {
            if (!block.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != "visioShape" ||
                !block.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Visio 图形文字位置无效。");
            var label = location.GetString();
            var match = label is { Length: <= 100 } ? Location.Match(label) : Match.Empty;
            if (!match.Success || !uint.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var shape))
                throw new InvalidDataException("Visio 图形标识无效。");
            var page = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var fragment = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
            fragments.TryGetValue((page, shape), out var previous);
            if (page > 512 || page < lastPage || fragment > 10000 || fragment != previous + 1)
                throw new InvalidDataException("Visio 文字段顺序无法确认。");
            fragments[(page, shape)] = fragment; lastPage = page;
        }
        var limited = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "partial";
        return "已读取 VSDX 声明页面及分组图形中保存的文字；动态字段和未知内联部分断开查找，母版继承、字段求值、图片、图形渲染和嵌入内容尚未检查" +
            (limited ? "；包或文字超过本次读取限额" : "");
    }
}
