using System.Globalization;
using System.Text;
using Search.Contracts;

namespace Search.Application;

/// <summary>Translates one editable reference row without changing its matching options.</summary>
public static class RuleTextVisual
{
    public static RuleTextVisualNode Read(WordListKind kind, RuleTextSource source, string expression)
    {
        var text = Normalize(source, expression);
        if (kind == WordListKind.Name)
        {
            var name = ReferenceBooleanNameExpression.Convert(text, source.Wildcards);
            var visual = FromName(name);
            _ = Write(kind, source, visual, RuleTextSource.NameKey(name));
            return visual;
        }
        if (kind != WordListKind.Content) throw Invalid();
        var body = ReferenceBooleanExpression.Convert(text, source.Wildcards, source.RegexOperands, source.ReferenceCase,
            source.LegacyLineLength, source.LegacyDefaultNearGap, source.LegacyLikeProfile);
        var condition = FromBody(body);
        _ = Write(kind, source, condition, RuleTextSource.BodyKey(body));
        return condition;
    }

    public static string Write(WordListKind kind, RuleTextSource source, RuleTextVisualNode condition) => Write(kind, source, condition, null);

    internal static string WriteVerifiedName(RuleTextSource options, NameCondition condition)
    {
        var copied = NameConditions.Copy(condition);
        return Write(WordListKind.Name, options, FromName(copied), RuleTextSource.NameKey(copied));
    }

    internal static string WriteVerifiedBody(RuleTextSource options, RuleCondition condition, bool allowExpandedLegacy = true)
    {
        var copied = allowExpandedLegacy ? RuleTemplates.CopyExpandedLegacy(condition) : RuleTemplates.CopyPreviousBudget(condition);
        return Write(WordListKind.Content, options, FromBody(copied), RuleTextSource.BodyKey(copied), allowExpandedLegacy);
    }

    private static string Write(WordListKind kind, RuleTextSource source, RuleTextVisualNode condition, string? originalKey,
        bool allowExpandedLegacy = true)
    {
        var text = new StringBuilder();
        var nodes = 0;
        Append(condition, 1);
        var expression = text.ToString();
        var normalized = Normalize(source, expression);
        var equivalent = kind switch
        {
            WordListKind.Name => (originalKey ?? RuleTextSource.NameKey(NameConditions.Copy(ToName(condition)))) ==
                RuleTextSource.NameKey(ReferenceBooleanNameExpression.Convert(normalized, source.Wildcards)),
            WordListKind.Content => (originalKey ?? RuleTextSource.BodyKey(allowExpandedLegacy ?
                RuleTemplates.CopyExpandedLegacy(ToBody(condition, source)) : RuleTemplates.CopyPreviousBudget(ToBody(condition, source)))) ==
                RuleTextSource.BodyKey(ReferenceBooleanExpression.Convert(normalized, source.Wildcards, source.RegexOperands,
                    source.ReferenceCase, source.LegacyLineLength, source.LegacyDefaultNearGap, source.LegacyLikeProfile,
                    allowExpandedLegacy: allowExpandedLegacy)),
            _ => false
        };
        if (!equivalent) throw Invalid();
        return expression;

        void Append(RuleTextVisualNode node, int depth)
        {
            if (node is null || depth > RuleTextVisualNode.MaximumDepth || ++nodes > RuleTextVisualNode.MaximumNodes ||
                node.Children is null || node.Text is null || node.Kind != RuleTextVisualKind.LineRange && node.LineRange is not null ||
                node.Kind != RuleTextVisualKind.VisualPattern && node.VisualPattern is not null ||
                node.Kind != RuleTextVisualKind.Near && node.Near is not null ||
                node.Kind is not (RuleTextVisualKind.LegacyNamePattern or RuleTextVisualKind.LegacyBodyPattern) && node.NameParts is not null) throw Invalid();
            switch (node.Kind)
            {
                case RuleTextVisualKind.Contains when node.Children.Length == 0:
                    CheckLine(node.Text);
                    if (kind == WordListKind.Content && source.RegexOperands) AppendPattern(LiteralPattern(node.Text));
                    else AppendLiteral(node.Text);
                    break;
                case RuleTextVisualKind.LegacyLike when kind == WordListKind.Content && node.Children.Length == 0 &&
                    source.LegacyLikeProfile is not null && !source.RegexOperands:
                    CheckLine(node.Text);
                    text.Append("LIKE ");
                    AppendLiteral(node.Text);
                    break;
                case RuleTextVisualKind.LegacyNamePattern when kind == WordListKind.Name && source.Wildcards &&
                    node.Text.Length == 0 && node.Children.Length == 0 && node.NameParts is { Length: > 0 and <= 64 } parts:
                    text.Append(NamePatternText(parts));
                    break;
                case RuleTextVisualKind.LegacyBodyPattern when kind == WordListKind.Content && source.Wildcards && !source.RegexOperands &&
                    node.Text.Length == 0 && node.Children.Length == 0 && node.NameParts is { Length: > 0 and <= 17 } bodyParts:
                    text.Append(BodyPatternText(bodyParts));
                    break;
                case RuleTextVisualKind.Not when node.Text.Length == 0 && node.Children.Length == 1:
                    text.Append("NOT ");
                    Append(node.Children[0], depth + 1);
                    break;
                case RuleTextVisualKind.LineRange when kind == WordListKind.Content && node.Text.Length == 0 &&
                    node.Children.Length == 1 && node.LineRange is { } range && range.IsValid():
                    text.Append("LINES:").Append(range.First.ToString(CultureInfo.InvariantCulture));
                    if (range.Last is { } end) text.Append('-').Append(end.ToString(CultureInfo.InvariantCulture));
                    else text.Append('+');
                    text.Append(" (");
                    Append(node.Children[0], depth + 1);
                    text.Append(')');
                    break;
                case RuleTextVisualKind.VisualPattern when kind == WordListKind.Content && node.Text.Length == 0 &&
                    node.Children.Length == 0 && node.VisualPattern is { } pattern:
                    AppendPattern(pattern);
                    break;
                case RuleTextVisualKind.Near when kind == WordListKind.Content && node.Text.Length == 0 &&
                    node.Children.Length == 0 && node.Near is { } near && NearConditionContract.IsValidGap(near.MaximumGap) &&
                    NearConditionContract.IsValidTerm(near.First) && NearConditionContract.IsValidTerm(near.Second):
                    text.Append('(');
                    AppendLiteral(near.First);
                    text.Append(" NEAR:").Append(near.MaximumGap.ToString(CultureInfo.InvariantCulture)).Append(' ');
                    AppendLiteral(near.Second);
                    text.Append(')');
                    break;
                case RuleTextVisualKind.All or RuleTextVisualKind.Any when node.Text.Length == 0 && node.Children.Length > 0:
                    text.Append('(');
                    for (var index = 0; index < node.Children.Length; index++)
                    {
                        if (index > 0) text.Append(node.Kind == RuleTextVisualKind.All ? " AND " : " OR ");
                        Append(node.Children[index], depth + 1);
                    }
                    text.Append(')');
                    break;
                default: throw Invalid();
            }
            if (text.Length > 4096) throw Invalid();
        }

        void AppendPattern(VisualPatternSpec pattern)
        {
            if (!source.RegexOperands) text.Append("REGEX ");
            AppendLiteral(ReferenceVisualPattern.Write(pattern));
        }

        void AppendLiteral(string literal)
        {
            // A terminal backslash would escape the closing quote in the reference grammar.
            if (literal.EndsWith('\\') && !literal.Any(char.IsWhiteSpace) && literal.IndexOfAny(['(', ')', '"']) < 0)
                text.Append(literal);
            else
                text.Append('"').Append(literal.Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
        }
    }

    private static RuleTextVisualNode FromName(NameCondition node) => node.Type switch
    {
        NameConditionType.Contains => Literal(node.Text),
        NameConditionType.Pattern => new(RuleTextVisualKind.LegacyNamePattern, "", []) { NameParts = node.Parts.Select(part => part with { }).ToArray() },
        NameConditionType.All => Group(RuleTextVisualKind.All, node.Children.Select(FromName)),
        NameConditionType.Any => Group(RuleTextVisualKind.Any, node.Children.Select(FromName)),
        NameConditionType.Not => Group(RuleTextVisualKind.Not, node.Children.Select(FromName)),
        _ => throw Invalid()
    };

    private static RuleTextVisualNode FromBody(RuleCondition node) => node.Type switch
    {
        ConditionType.Words when node.Words.Length == 1 => Literal(node.Words[0]),
        ConditionType.Words => Group(node.RequireAll ? RuleTextVisualKind.All : RuleTextVisualKind.Any, node.Words.Select(Literal)),
        ConditionType.All => Group(RuleTextVisualKind.All, node.Children.Select(FromBody)),
        ConditionType.Any => Group(RuleTextVisualKind.Any, node.Children.Select(FromBody)),
        ConditionType.Not => Group(RuleTextVisualKind.Not, node.Children.Select(FromBody)),
        ConditionType.LineRange => Group(RuleTextVisualKind.LineRange, node.Children.Select(FromBody)) with { LineRange = node.LineRange },
        ConditionType.VisualPattern => new(RuleTextVisualKind.VisualPattern, "", []) { VisualPattern = node.VisualPattern },
        ConditionType.FuzzyText when node.FuzzyText is { LegacyLikeProfile: not null } like =>
            new(RuleTextVisualKind.LegacyLike, like.Text, []),
        ConditionType.LegacyWordPattern when node.Words is [var pattern] =>
            new(RuleTextVisualKind.LegacyBodyPattern, "", []) { NameParts = BodyPatternParts(pattern) },
        ConditionType.Near when node.SeparateNearTerms && node.Words is [var first, var second] && node.MaximumGap is { } gap =>
            new(RuleTextVisualKind.Near, "", []) { Near = new(first, second, gap) },
        _ => throw Invalid()
    };

    private static NameCondition ToName(RuleTextVisualNode node) => node.Kind switch
    {
        RuleTextVisualKind.Contains => new() { Type = NameConditionType.Contains, Text = node.Text },
        RuleTextVisualKind.LegacyNamePattern => ReferenceBooleanNameExpression.Atom(NamePatternText(node.NameParts!), wildcard: true),
        RuleTextVisualKind.Not => new() { Type = NameConditionType.Not, Children = [ToName(node.Children[0])] },
        _ => ReferenceBooleanNameExpression.Combine(node.Kind == RuleTextVisualKind.All ? NameConditionType.All : NameConditionType.Any,
            node.Children.Select(ToName).ToArray())
    };

    private static RuleCondition ToBody(RuleTextVisualNode node, RuleTextSource source) => node.Kind switch
    {
        RuleTextVisualKind.Contains when source.RegexOperands => PatternCondition(LiteralPattern(node.Text), source.ReferenceCase),
        RuleTextVisualKind.Contains => new() { Words = [node.Text] },
        RuleTextVisualKind.LegacyLike when source.LegacyLikeProfile is { } profile =>
            new() { Type = ConditionType.FuzzyText, FuzzyText = new() { Text = node.Text, LegacyLikeProfile = profile } },
        RuleTextVisualKind.LegacyBodyPattern => new() { Type = ConditionType.LegacyWordPattern,
            Words = [BodyPatternText(node.NameParts!)], LegacyLineLength = source.LegacyLineLength },
        RuleTextVisualKind.Not => new() { Type = ConditionType.Not, Children = [ToBody(node.Children[0], source)] },
        RuleTextVisualKind.LineRange => new() { Type = ConditionType.LineRange, LineRange = node.LineRange, Children = [ToBody(node.Children[0], source)] },
        RuleTextVisualKind.VisualPattern when node.VisualPattern is { } pattern => PatternCondition(pattern, source.ReferenceCase),
        RuleTextVisualKind.Near when node.Near is { } near => new()
        {
            Type = ConditionType.Near, Words = [near.First, near.Second], MaximumGap = near.MaximumGap, SeparateNearTerms = true
        },
        _ => ReferenceBooleanExpression.Combine(node.Kind == RuleTextVisualKind.All ? ConditionType.All : ConditionType.Any,
            node.Children.Select(child => ToBody(child, source)).ToArray())
    };

    private static VisualPatternSpec LiteralPattern(string text) => new(false, [new(VisualPatternPartKind.Literal, text)]);

    private static RuleCondition PatternCondition(VisualPatternSpec pattern, bool referenceCase) => new()
    {
        Type = ConditionType.VisualPattern, VisualPattern = ReferenceVisualPattern.Parse(ReferenceVisualPattern.Write(pattern), referenceCase)
    };

    private static RuleTextVisualNode Literal(string text) => new(RuleTextVisualKind.Contains, text, []);
    private static RuleTextVisualNode Group(RuleTextVisualKind kind, IEnumerable<RuleTextVisualNode> children) => new(kind, "", children.ToArray());

    private static string NamePatternText(NamePart[] parts)
    {
        if (parts is not { Length: > 0 and <= 64 }) throw Invalid();
        var text = new StringBuilder();
        foreach (var part in parts)
        {
            if (part is null || part.Text is null) throw Invalid();
            switch (part.Type)
            {
                case NamePartType.Text when part.Text.Length > 0 && !part.Text.Any(char.IsWhiteSpace) &&
                    part.Text.IndexOfAny(['*', '?', '<', '>', '(', ')', '"', '\0']) < 0 &&
                    PreviewLayoutContract.WellFormed(part.Text): text.Append(part.Text); break;
                case NamePartType.AnyText when part.Text.Length == 0: text.Append('*'); break;
                case NamePartType.LegacyCharacter when part.Text.Length == 0: text.Append('?'); break;
                case NamePartType.LegacyWordStart when part.Text.Length == 0: text.Append('<'); break;
                case NamePartType.LegacyWordEnd when part.Text.Length == 0: text.Append('>'); break;
                default: throw Invalid();
            }
            if (text.Length > 4096) throw Invalid();
        }
        return text.ToString();
    }

    private static NamePart[] BodyPatternParts(string pattern)
    {
        var fragments = pattern.Split('*');
        var parts = new List<NamePart>();
        for (var index = 0; index < fragments.Length; index++)
        {
            if (index > 0) parts.Add(new() { Type = NamePartType.AnyText });
            parts.Add(new() { Type = NamePartType.Text, Text = fragments[index] });
        }
        return parts.ToArray();
    }

    private static string BodyPatternText(NamePart[] parts)
    {
        if (parts is not { Length: >= 3 and <= 17 } || parts.Length % 2 == 0) throw Invalid();
        var text = new StringBuilder();
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            if (part is null || part.Text is null) throw Invalid();
            if (index % 2 == 0 && part.Type == NamePartType.Text && part.Text.Length > 0 && !part.Text.Contains('*'))
                text.Append(part.Text);
            else if (index % 2 == 1 && part.Type == NamePartType.AnyText && part.Text.Length == 0)
                text.Append('*');
            else throw Invalid();
            if (text.Length > 256) throw Invalid();
        }
        var pattern = text.ToString();
        if (!LegacyWordPatternContract.IsValid(pattern)) throw Invalid();
        return pattern;
    }

    private static string Normalize(RuleTextSource source, string expression)
    {
        CheckLine(expression);
        return source.NormalizeQuotes ? ReferenceBooleanExpression.NormalizeReferenceQuotes(expression) : expression;
    }

    private static void CheckLine(string text)
    {
        if (text.Length is < 1 or > 4096 || string.IsNullOrWhiteSpace(text) || text.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
            !PreviewLayoutContract.WellFormed(text)) throw Invalid();
    }

    private static ArgumentException Invalid() => new("此条目无法用可视条件完整表示。请检查文字和组合，或保留原文编辑。");
}
