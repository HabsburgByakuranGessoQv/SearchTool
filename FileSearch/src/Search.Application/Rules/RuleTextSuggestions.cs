using Search.Contracts;

namespace Search.Application;

/// <summary>Offers choices only for rows rejected by the original parser. Never rewrites the submitted rule.</summary>
internal static class RuleTextSuggestions
{
    internal static ReferenceWordListIssue[] ForRejectedEntries(RuleTextImportRequest request,
        ReferenceWordListIssue[] issues, WordListEntry[] entries, bool allowExpandedLegacy, CancellationToken token)
    {
        if (request.RegexOperands) return issues;
        var index = 0;
        for (var i = 0; i < issues.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var issue = issues[i];
            if (issue.Line <= 0 || issue.Code is not (RuleTextDiagnosticCode.Quotes or RuleTextDiagnosticCode.MissingClose))
                continue;
            while (index < entries.Length && entries[index].Line < issue.Line) index++;
            if (index == entries.Length || entries[index].Line != issue.Line) continue;
            var text = entries[index].Text;
            if (issue.Code == RuleTextDiagnosticCode.MissingClose)
            {
                // Only the grammar's end-of-input marker can trigger this suggestion.
                if (issue.Column != text.Length + 1 || issue.SpanLength != 0) continue;
                var candidate = text + ")";
                if (Check(candidate, out var effect))
                    issues[i] = issue with { Suggestions = [new("Close", candidate, effect ?? "在行尾补上右括号，结束这组条件。")] };
                continue;
            }
            // Embedded, mixed and nested quotes need manual review. Do not switch a file-wide option.
            var phrase = text.Trim();
            if (request.NormalizeQuotes || phrase.Length < 3 || phrase[0] != '“' || phrase[^1] != '”' ||
                phrase[1..^1].AsSpan().IndexOfAny(ReferenceWordListContract.SupportedStyledQuotes) >= 0 ||
                phrase.AsSpan().IndexOfAny('"', '\\') >= 0 || string.IsNullOrWhiteSpace(phrase[1..^1])) continue;
            var offset = text.Length - text.TrimStart().Length;
            var plain = text[..offset] + "\"" + phrase[1..^1] + "\"" + text[(offset + phrase.Length)..];
            var literal = text[..offset] + "\"" + phrase + "\"" + text[(offset + phrase.Length)..];
            if (Check(plain, out _) && Check(literal, out _))
                issues[i] = issue with
                {
                    Suggestions = [new("Phrase", plain, "只查引号里的文字"), new("Literal", literal, "连同原来的引号一起查")]
                };

            bool Check(string candidate, out string? effect)
            {
                effect = null;
                if (candidate.Length > 4096) return false;
                WordListEntry[] row = [new(issue.Line, candidate)];
                if (request.Kind == WordListKind.Name)
                {
                    var (name, errors) = ReferenceNameWordListConverter.ConvertEntries(row, request.Wildcards,
                        request.RequireAll, request.NormalizeQuotes, token);
                    if (name is null || errors.Length != 0) return false;
                    effect = Describe(name);
                }
                else
                {
                    var (condition, errors) = ReferenceWordListConverter.ConvertEntries(row, request.Wildcards,
                        request.RequireAll, request.NormalizeQuotes, token, legacyLineLength: request.LegacyLineLength,
                        legacyDefaultNearGap: request.LegacyDefaultNearGap, legacyLikeProfile: request.LegacyLikeProfile,
                        countMatchedRows: request.CountMatchedRows, allowExpandedLegacy: allowExpandedLegacy);
                    if (condition is null || errors.Length != 0) return false;
                    effect = Describe(condition);
                }
                return true;
            }
        }
        return issues;
    }

    // Capture the meaning before adjacent words are folded or large groups are split.
    // A short label describes only the top-level relation. Keep the source visible beside it.
    internal static string Summarize(RuleCondition row) => Describe(row) ?? (row.Type switch
    {
        ConditionType.Not => "排除",
        ConditionType.All when row.Children.Any(c => c.Type == ConditionType.Not) => "同时满足，含排除条件",
        ConditionType.All => "同时满足",
        ConditionType.Any => "满足任一项",
        ConditionType.Near => "按词距查找",
        ConditionType.FuzzyText => "查找近似文字",
        ConditionType.LegacyWordPattern => "按文字样式查找",
        ConditionType.Words => row.RequireAll ? "包含全部词语" : "包含任一词语",
        _ => "查看整组条件"
    });

    internal static string Summarize(NameCondition row) => Describe(row) ?? (row.Type switch
    {
        NameConditionType.Not => "排除",
        NameConditionType.All when row.Children.Any(c => c.Type == NameConditionType.Not) => "同时满足，含排除条件",
        NameConditionType.All => "同时满足",
        NameConditionType.Any => "满足任一项",
        NameConditionType.Pattern => "按名称样式查找",
        NameConditionType.Contains => "包含",
        _ => "查看整组条件"
    });

    // Explain only small groups with unambiguous literal operands. Preserve nested group boundaries.
    private static string? Describe(RuleCondition condition) => condition.Type switch
    {
        ConditionType.LegacyMatchedRows when condition.Children.Length == 1 => Describe(condition.Children[0]),
        ConditionType.Words => Group(condition.RequireAll, condition.Words.Select(Literal)),
        ConditionType.All or ConditionType.Any => Group(condition.Type == ConditionType.All, condition.Children.Select(Describe)),
        _ => null
    };

    private static string? Describe(NameCondition condition) => condition.Type switch
    {
        NameConditionType.Contains => Literal(condition.Text),
        NameConditionType.All or NameConditionType.Any => Group(condition.Type == NameConditionType.All, condition.Children.Select(Describe)),
        _ => null
    };

    private static string? Literal(string text) => text.Length is > 0 and <= 24 && text.AsSpan().IndexOfAny('「', '」') < 0
        ? "包含「" + text + "」" : null;

    private static string? Group(bool all, IEnumerable<string?> parts)
    {
        var items = parts.Take(5).ToArray();
        if (items.Length is < 1 or > 4 || items.Contains(null)) return null;
        if (items.Length == 1) return items[0];
        var joined = string.Join(all ? " 并且 " : " 或者 ", items);
        return joined.Length <= 72 ? "（" + joined + "）" : null;
    }
}
