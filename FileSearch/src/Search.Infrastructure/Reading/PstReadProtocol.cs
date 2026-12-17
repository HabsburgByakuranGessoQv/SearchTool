using System.Text.Json;
using System.Text.RegularExpressions;

namespace Search.Infrastructure.Reading;

internal static class PstReadProtocol
{
    private static readonly Regex FolderLocation = new(@"\APST / 文件夹 NID [0-9a-f]{1,8} / 名称\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex MessageLocation = new(@"\APST / 文件夹 NID [0-9a-f]{1,8} / 邮件 NID [0-9a-f]{1,8} / (主题|发件人|发件地址|收件人显示值|抄送显示值|密送显示值|纯文本正文|HTML正文|RTF正文)\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex ContactLocation = new(@"\APST / 文件夹 NID [0-9a-f]{1,8} / 联系人 NID [0-9a-f]{1,8} / (显示名|名|姓|公司|职务|部门|办公室|公司电话|住宅电话|移动电话|邮寄地址|公司街道|公司邮编|住宅街道|纯文本备注|HTML备注|RTF备注|邮箱[1-3] / (显示名|地址类型|地址|原显示名))\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    internal static bool IsExtension(string extension) => extension.Equals(".pst", StringComparison.OrdinalIgnoreCase);
    internal static string? Describe(JsonElement root, string extension)
    {
        var pst = IsExtension(extension);
        var declared = root.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String &&
            scope.GetString() == "pstUnicodeMessages+contacts+html+rtf";
        var hasUncertain = root.TryGetProperty("uncertainPst", out var uncertain);
        if (!pst)
        {
            if (declared || hasUncertain) throw new InvalidDataException("PST 字段来源无效。");
            return null;
        }
        if (!declared || hasUncertain && uncertain.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("PST 读取范围无法确认。");
        foreach (var block in root.GetProperty("blocks").EnumerateArray())
        {
            if (!block.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String ||
                !block.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("PST 字段位置无效。");
            var label = location.GetString();
            if (label is null || label.Length > 256 || !(kind.GetString() switch
                {
                    "pstFolder" => FolderLocation.IsMatch(label),
                    "pstMessage" => MessageLocation.IsMatch(label),
                    "pstContact" => ContactLocation.IsMatch(label),
                    _ => false
                })) throw new InvalidDataException("PST 字段位置无效。");
        }
        var limited = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "partial";
        return "已读取经典 Unicode PST 中可确认的目录、邮件及联系人字段；正文按纯文本、HTML结构文字、限定RTF依次选一份，不重复计算多种表示；不执行CSS布局，附件、图片/照片、复杂RTF/属性及其他项目尚未检查，仓库完整性未验证" +
            (limited ? "；仓库或正文超过本次读取限额" : "") +
            (hasUncertain && uncertain.GetBoolean() ? "；部分节点、字段或编码无法确认，未纳入查找" : "");
    }
}
