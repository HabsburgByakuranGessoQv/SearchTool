using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Search.Infrastructure.Reading;

internal static class XlsbReadProtocol
{
    private static readonly Regex Location = new(@"\AXLSB / 工作表 ([1-9][0-9]{0,2}) / ([A-Z]{1,3})([1-9][0-9]{0,6}) / (保存值|公式保存值)\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    internal static bool IsExtension(string extension) => extension.Equals(".xlsb", StringComparison.OrdinalIgnoreCase);
    internal static string? Describe(JsonElement root, string extension)
    {
        var declared = root.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String &&
            scope.GetString() == "xlsbStoredCellValues";
        if (!IsExtension(extension))
        {
            if (declared) throw new InvalidDataException("XLSB 字段来源无效。");
            return null;
        }
        if (!declared) throw new InvalidDataException("XLSB 读取范围无法确认。");
        var lastSheet = 0; var lastRow = 0; var lastColumn = 0;
        foreach (var block in root.GetProperty("blocks").EnumerateArray())
        {
            if (!block.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String ||
                !block.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("XLSB 单元格位置无效。");
            var label = location.GetString();
            var match = label is { Length: <= 100 } ? Location.Match(label) : Match.Empty;
            if (!match.Success) throw new InvalidDataException("XLSB 单元格位置无效。");
            var sheet = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var row = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
            var column = match.Groups[2].Value.Aggregate(0, (value, character) => value * 26 + character - 'A' + 1);
            if (sheet > 512 || row > 1048576 || column > 16384 || sheet < lastSheet ||
                sheet == lastSheet && (row < lastRow || row == lastRow && column <= lastColumn) ||
                kind.GetString() != (match.Groups[4].Value == "公式保存值" ? "xlsbCached" : "xlsbCell"))
                throw new InvalidDataException("XLSB 单元格顺序或来源无法确认。");
            lastSheet = sheet; lastRow = row; lastColumn = column;
        }
        var limited = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "partial";
        return "已读取 XLSB 普通工作表可确认的单元格保存值，含已保存公式结果；数字按原数值表达，未应用显示格式或计算公式，拼音辅助字符串、批注、页眉页脚、图形和嵌入等尚未检查" +
            (limited ? "；工作簿或文字超过本次读取限额" : "");
    }
}
