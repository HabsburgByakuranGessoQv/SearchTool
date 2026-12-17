using Search.Contracts;

namespace Search.Application;

/// <summary>Converts confirmed reference filename behavior to existing visual name conditions.</summary>
public static class ReferenceBooleanNameExpression
{
    public static NameCondition Convert(string expression, bool wildcards)
    {
        var result = NameConditions.Copy(ReferenceBooleanExpression.ConvertName(expression, wildcards));
        _ = NameConditions.Compile(result, matchCase: false);
        return result;
    }

    internal static NameCondition Atom(string value, bool wildcard)
    {
        if (!wildcard) return new() { Type = NameConditionType.Contains, Text = value };
        var wordStart = value[0] == '<';
        var wordEnd = value[^1] == '>';
        var hasBoundary = wordStart || wordEnd;
        var pattern = value[(wordStart ? 1 : 0)..(wordEnd ? ^1 : ^0)];
        if (pattern.Length == 0 || pattern.IndexOfAny(['<', '>']) >= 0)
            throw new ArgumentException("词首符号只能放在文字前，词尾符号只能放在文字后。请填写要查找的文字或样式。");
        if (!hasBoundary)
        {
            pattern = pattern.Trim('*');
            if (pattern.Length == 0) return new() { Type = NameConditionType.Pattern, Parts = [new() { Type = NamePartType.AnyText }] };
            if (pattern.IndexOfAny(['*', '?']) < 0) return new() { Type = NameConditionType.Contains, Text = pattern };
        }
        var parts = new List<NamePart>();
        if (wordStart) parts.Add(new() { Type = NamePartType.LegacyWordStart });
        for (var position = 0; position < pattern.Length;)
        {
            var next = pattern.AsSpan(position).IndexOfAny('*', '?');
            if (next < 0) next = pattern.Length - position;
            if (next > 0)
            {
                parts.Add(new() { Type = NamePartType.Text, Text = pattern.Substring(position, next) });
                position += next;
            }
            if (position == pattern.Length) break;
            if (pattern[position++] == '?') parts.Add(new() { Type = NamePartType.LegacyCharacter });
            else
            {
                parts.Add(new() { Type = NamePartType.AnyText });
                while (position < pattern.Length && pattern[position] == '*') position++;
            }
        }
        if (wordEnd) parts.Add(new() { Type = NamePartType.LegacyWordEnd });
        return new() { Type = NameConditionType.Pattern, Parts = parts.ToArray() };
    }

    internal static NameCondition Combine(NameConditionType type, IReadOnlyList<NameCondition> values)
    {
        if (type is not (NameConditionType.All or NameConditionType.Any) || values.Count == 0)
            throw new ArgumentException("名称组合条件无效。");
        var level = values.ToArray();
        while (level.Length > 64)
            level = level.Chunk(64).Select(group => group.Length == 1 ? group[0] :
                new NameCondition { Type = type, Children = group }).ToArray();
        return level.Length == 1 ? level[0] : new NameCondition { Type = type, Children = level };
    }
}
