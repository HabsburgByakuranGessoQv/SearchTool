using System.Globalization;
using System.Text;

namespace Search.Contracts;

public static class PortableSearchCaption
{
    internal const int MaximumLength = 320;

    public static string Describe(ScanRequest request)
    {
        var name = request.NameCondition is { } condition
            ? NameSample(condition) : request.NameContains;
        var content = request.Content is { } body ? ContentSample(body) : null;
        var rules = request.SelectedRules;
        var parts = new List<string>(3);
        if (name is { Length: > 0 })
            parts.Add((request.NameScope == FileNameScope.FullPath ? "路径 " : "名称 ") + Short(name));
        if (content is { Length: > 0 }) parts.Add("内容 " + Short(content));
        if (rules.Length > 0)
            parts.Add("规则 " + Short(rules[0].Name) + (rules.Length > 1 ? $" 等 {rules.Length} 个" : ""));
        if (parts.Count == 0 && request.Extensions is [var extension, ..])
            parts.Add(extension.Length == 0 ? "无扩展名" : "类型 " + Short(extension));
        if (parts.Count == 0)
            return request.ResultScope is not null ? "在已有结果中查找" :
                request.Roots is [var root, ..] ? "位置 " + Short(root) : "全部文件";
        return string.Join(" · ", parts);
    }

    private static string? NameSample(NameCondition condition) =>
        condition.WordList is { } list ? Path.GetFileName(list.Path) :
        condition.Text.Length > 0 ? condition.Text :
        condition.Parts.FirstOrDefault(part => part.Type == NamePartType.Text)?.Text ??
        condition.Children.Select(NameSample).FirstOrDefault(value => !string.IsNullOrEmpty(value)) ??
        (condition.Type == NameConditionType.NoExtension ? "无扩展名" : null);

    private static string? ContentSample(RuleCondition condition) =>
        condition.WordList is { } list ? Path.GetFileName(list.Path) :
        condition.FuzzyText?.Text ?? condition.Words.FirstOrDefault() ??
        condition.Children.Select(ContentSample).FirstOrDefault(value => !string.IsNullOrEmpty(value));

    private static string Short(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "（空白）";
        var text = new StringBuilder();
        var count = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (count++ == 44) { text.Append('…'); break; }
            if (Hidden(rune)) text.Append(' ');
            else text.Append(rune);
        }
        var trimmed = text.ToString().Trim();
        return trimmed.Length == 0 ? "（空白）" : trimmed;
    }

    internal static bool IsValid(string? value) =>
        value is { Length: > 0 and <= MaximumLength } && !string.IsNullOrWhiteSpace(value) &&
        PreviewLayoutContract.WellFormed(value) && !value.EnumerateRunes().Any(Hidden);

    private static bool Hidden(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}
