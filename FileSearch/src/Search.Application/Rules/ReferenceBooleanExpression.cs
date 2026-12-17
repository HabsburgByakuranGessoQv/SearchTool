using System.Globalization;
using Search.Contracts;

namespace Search.Application;

/// <summary>Converts a confirmed whole-file Boolean expression without guessing unsupported semantics.</summary>
public static class ReferenceBooleanExpression
{
    private const string StyledQuotes = ReferenceWordListContract.SupportedStyledQuotes;
    private static readonly char[] StyledQuoteCharacters = StyledQuotes.ToCharArray();
    internal static string NormalizeReferenceQuotes(string expression)
    {
        if (expression.IndexOfAny(StyledQuoteCharacters) < 0) return expression;
        var mixedAt = expression.IndexOfAny(['"', '\\']);
        if (mixedAt >= 0)
            throw new ReferenceExpressionDiagnostic("样式引号与英文引号或反斜杠混用，请先核对这一行。", mixedAt, 1);
        return new string(expression.Select(character => StyledQuotes.Contains(character) ? '"' : character).ToArray());
    }

    public static RuleCondition Convert(string expression, bool wildcards) => Convert(expression, wildcards, regexOperands: false);

    public static RuleCondition ConvertRegexOperands(string expression) => Convert(expression, wildcards: false, regexOperands: true);

    internal static RuleCondition Convert(string expression, bool wildcards, bool regexOperands, bool referenceCase = true,
        int? legacyLineLength = null, int? legacyDefaultNearGap = null, int? legacyLikeProfile = null,
        Func<string, RuleCondition>? fileListResolver = null, bool allowExpandedLegacy = true)
    {
        if (!LegacyWordPatternContract.IsValidLineLength(legacyLineLength) || legacyLineLength is not null && (!wildcards || regexOperands))
            throw new ArgumentException("旧版长行设置只适用于启用了可变文字的正文词表。");
        if (!NearConditionContract.IsValidLegacyDefault(legacyDefaultNearGap, regexOperands))
            throw new ArgumentException("旧词距须为 0 至 32768，仅适用于普通正文词表。");
        if (legacyLikeProfile is not null && (legacyLikeProfile is < 0 or > 2 || regexOperands))
            throw new ArgumentException("请确认原词表使用的旧版相似方式。");
        var result = new Parser<RuleCondition>(expression, wildcards && !regexOperands, name: false,
            token => token.Kind switch
            {
                Kind.FileList => fileListResolver!(token.Value),
                Kind.Regex => new() { Type = ConditionType.VisualPattern, VisualPattern = ReferenceVisualPattern.Parse(token.Value, referenceCase) },
                Kind.Like => new() { Type = ConditionType.FuzzyText, FuzzyText = new() { Text = token.Value, LegacyLikeProfile = legacyLikeProfile } },
                Kind.BodyStar or Kind.NegativeBodyStar => new()
                {
                    Type = ConditionType.LegacyWordPattern, Words = [token.Value], LegacyLineLength = legacyLineLength
                },
                _ => new() { Words = [token.Value] }
            },
            child => new() { Type = ConditionType.Not, Children = [child] },
            (any, children) => Combine(any ? ConditionType.Any : ConditionType.All, children),
            (range, child) => new() { Type = ConditionType.LineRange, LineRange = range, Children = [child] },
            (first, second, gap) => new() { Type = ConditionType.Near, Words = [first, second], MaximumGap = gap, SeparateNearTerms = true },
            regexOperands, legacyDefaultNearGap, legacyLikeProfile, fileListResolver is not null).Parse();
        result = allowExpandedLegacy ? RuleTemplates.CopyExpandedLegacy(result) : RuleTemplates.CopyPreviousBudget(result);
        RuleTemplates.Validate(result, false, allowExpandedLegacy);
        return result;
    }

    internal static NameCondition ConvertName(string expression, bool wildcards) =>
        new Parser<NameCondition>(expression, wildcards, name: true,
            token => ReferenceBooleanNameExpression.Atom(token.Value, token.Kind == Kind.NameWildcard),
            child => new() { Type = NameConditionType.Not, Children = [child] },
            (any, children) => ReferenceBooleanNameExpression.Combine(any ? NameConditionType.Any : NameConditionType.All, children)).Parse();

    private enum Kind { End, Open, Close, Word, NameWildcard, BodyStar, NegativeBodyStar, NegativeEdgeWildcard, And, Or, Not, Lines, Regex, Near, Like, FileList }
    private readonly record struct Token(Kind Kind, string Value = "", ContentLineRange? Range = null, int Gap = 0, int Offset = 0, int Length = 0);

    internal static RuleCondition Combine(ConditionType type, IReadOnlyList<RuleCondition> values)
    {
        if (type is not (ConditionType.All or ConditionType.Any) || values.Count == 0) throw Invalid();
        var children = new List<RuleCondition>();
        var literals = new List<string>();
        var all = type == ConditionType.All;
        void Flush()
        {
            if (literals.Count == 0) return;
            children.Add(new RuleCondition { Words = literals.ToArray(), RequireAll = all && literals.Count > 1 });
            literals.Clear();
        }
        foreach (var value in values)
        {
            if (value.Type == ConditionType.Words && value.Children.Length == 0 &&
                (value.Words.Length == 1 || value.RequireAll == all)) literals.AddRange(value.Words);
            else { Flush(); children.Add(value); }
        }
        Flush();
        return children.Count == 1 ? children[0] : new RuleCondition { Type = type, Children = children.ToArray() };
    }

    private sealed class Parser<T>(string text, bool wildcards, bool name, Func<Token, T> atom,
        Func<T, T> negate, Func<bool, IReadOnlyList<T>, T> combine, Func<ContentLineRange, T, T>? limitLines = null,
        Func<string, string, int, T>? near = null, bool regexOperands = false, int? legacyDefaultNearGap = null, int? legacyLikeProfile = null,
        bool allowFileLists = false)
    {
        private int position, nodes;
        private Token? lookahead;
        private Token? lastTaken;

        internal T Parse()
        {
            ArgumentNullException.ThrowIfNull(text);
            if (text.Length is < 1 or > 4096) throw Invalid();
            try
            {
                var result = Group(0);
                if (Next().Kind != Kind.End) throw Invalid();
                return result;
            }
            catch (ReferenceExpressionDiagnostic) { throw; }
            catch (ArgumentException error)
            {
                var token = lookahead ?? lastTaken ?? new Token(Kind.End, Offset: Math.Min(position, text.Length));
                throw Diagnostic(error, token);
            }
        }

        private Token Next() => lookahead ??= Read();
        private Token Take() { var token = Next(); lookahead = null; lastTaken = token; return token; }
        private void CountNode()
        {
            if (++nodes > 2048) throw Invalid();
        }

        private T Group(int depth, bool negated = false)
        {
            if (depth >= 64) throw Invalid();
            var values = new List<T> { Operand(depth, negated, allowNear: true) };
            List<T>? alternatives = null;
            while (true)
            {
                var kind = Next().Kind;
                if (kind is Kind.End or Kind.Close) break;
                if (kind == Kind.Or)
                {
                    Take();
                    // The old body parser treats repeated OR as one separator.
                    while (!name && Next().Kind == Kind.Or) Take();
                    // FileLocator Pro 8.5 binds explicit and implicit conjunctions before OR in both fields.
                    (alternatives ??= []).Add(FinishConjunction());
                    values.Clear();
                }
                else if (kind == Kind.And) Take();
                else if (kind is not (Kind.Word or Kind.NameWildcard or Kind.BodyStar or Kind.NegativeBodyStar or Kind.NegativeEdgeWildcard
                    or Kind.Open or Kind.Not or Kind.Lines or Kind.Regex or Kind.Like or Kind.FileList)) throw Invalid();
                values.Add(Operand(depth, negated));
            }
            if (alternatives is null) return FinishConjunction();
            alternatives.Add(FinishConjunction());
            return combine(true, alternatives);

            T FinishConjunction() => values.Count == 1 ? values[0] : combine(false, values);
        }

        private T Operand(int depth, bool negated, bool allowNear = false)
        {
            if (depth >= 64) throw Invalid();
            var token = Take();
            if (token.Kind == Kind.Lines)
            {
                if (limitLines is null || token.Range is not { } range || Next().Kind != Kind.Open)
                    throw new ArgumentException("请在 LINES 行范围后用括号标明要限定的条件。");
                CountNode();
                return limitLines(range, Operand(depth + 1, negated));
            }
            if (token.Kind == Kind.Not)
            {
                CountNode();
                return negate(Operand(depth + 1, !negated));
            }
            if (token.Kind == Kind.Open)
            {
                var value = Group(depth + 1, negated);
                var closing = Take();
                if (closing.Kind == Kind.End)
                    throw new ReferenceExpressionDiagnostic(Invalid().Message, closing.Offset, closing.Length,
                        code: RuleTextDiagnosticCode.MissingClose);
                if (closing.Kind != Kind.Close) throw Invalid();
                return value;
            }
            if ((token.Kind is Kind.NegativeEdgeWildcard or Kind.NegativeBodyStar) && !negated)
                throw new ArgumentException("包含 *、?、< 或 > 的可变文字，暂不能转换。");
            if (token.Kind is not (Kind.Word or Kind.NameWildcard or Kind.BodyStar or Kind.NegativeBodyStar or Kind.NegativeEdgeWildcard or Kind.Regex or Kind.Like or Kind.FileList)) throw Invalid();
            CountNode();
            if (Next().Kind == Kind.Near)
            {
                var gap = Take().Gap;
                var second = Take();
                if (near is null || token.Kind != Kind.Word || second.Kind != Kind.Word)
                    throw new ArgumentException("词距需要两段普通文字，不能使用样式或条件组。");
                if (!allowNear || Next().Kind is not (Kind.End or Kind.Close))
                    throw new ArgumentException("词距与其他条件组合时，请用一对括号括住两段文字和距离。");
                return near(token.Value, second.Value, gap);
            }
            try { return atom(token); }
            catch (ReferenceExpressionDiagnostic) { throw; }
            catch (ArgumentException error) { throw Diagnostic(error, token); }
        }

        private Token Read()
        {
            var start = position;
            while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
            try { return ReadCore() with { Offset = start, Length = Math.Max(0, position - start) }; }
            catch (ReferenceExpressionDiagnostic) { throw; }
            catch (ArgumentException error)
            { throw new ReferenceExpressionDiagnostic(error.Message, start, Math.Max(0, position - start), error); }
        }

        private static ReferenceExpressionDiagnostic Diagnostic(ArgumentException error, Token token) =>
            new(error.Message, token.Offset, token.Length, error);

        private Token ReadCore()
        {
            while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
            if (position == text.Length) return new(Kind.End);
            var character = text[position++];
            if (character == '(') return new(Kind.Open);
            if (character == ')') return new(Kind.Close);
            if (character == '"') return new(regexOperands ? Kind.Regex : Kind.Word, ReadQuoted());
            var begin = position - 1;
            while (position < text.Length && !char.IsWhiteSpace(text[position]) && text[position] is not ('(' or ')' or '"')) position++;
            if (!name && wildcards && text.AsSpan(position).StartsWith("\"*\"", StringComparison.Ordinal))
            {
                // An attached quote pair around a star stays literal punctuation in the old body matcher.
                var end = position + 3;
                while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not ('(' or ')' or '"')) end++;
                var attached = text[begin..end];
                if (LegacyWordPatternContract.IsValid(attached))
                { position = end; return new(Kind.BodyStar, attached); }
            }
            var word = text[begin..position];
            var styledQuote = word.IndexOfAny(StyledQuoteCharacters);
            if (styledQuote >= 0)
                throw new ReferenceExpressionDiagnostic("含弯引号或样式引号，请确认匹配方式。作为语法引号可启用样式引号识别；要连同引号按原文查找，请用英文双引号包住整段。",
                    begin + styledQuote, 1, code: RuleTextDiagnosticCode.Quotes);
            if (word is "AND") return new(Kind.And);
            if (word is "OR") return new(Kind.Or);
            if (word is "NOT") return new(Kind.Not);
            if (!name && !regexOperands && allowFileLists && word == "FILELIST")
            {
                if (position == text.Length || !char.IsWhiteSpace(text[position])) throw Invalid();
                while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
                if (position == text.Length || text[position++] != '"') throw Invalid();
                // This is a Windows path, not the ordinary text operand's quote-escape grammar.
                var pathStart = position;
                while (position < text.Length && text[position] != '"') position++;
                if (position == text.Length) throw Invalid();
                var path = text[pathStart..position++];
                if (position < text.Length && !char.IsWhiteSpace(text[position]) && text[position] != ')') throw Invalid();
                return new(Kind.FileList, WordListContract.CopyReference(new() { Path = path }).Path);
            }
            if (!name && word == "LIKE")
            {
                if (legacyLikeProfile is null)
                    throw new ReferenceExpressionDiagnostic("此条使用旧版相似查找，请先确认原来的相似方式。", begin, word.Length,
                        code: regexOperands ? null : RuleTextDiagnosticCode.NeedProfile);
                if (position == text.Length || !char.IsWhiteSpace(text[position])) throw Invalid();
                while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
                if (text.AsSpan(position).StartsWith("LIKE", StringComparison.Ordinal) &&
                    (position + 4 == text.Length || char.IsWhiteSpace(text[position + 4]) || text[position + 4] is '(' or ')' or '"'))
                    throw Invalid();
                var operand = Read();
                if (operand.Kind != Kind.Word)
                    throw new ArgumentException("此条相似查找需要文字，请检查原条件。");
                return new(Kind.Like, operand.Value);
            }
            if (!name && word == "REGEX")
            {
                if (position == text.Length || !char.IsWhiteSpace(text[position])) throw ReferenceVisualPattern.Unsupported();
                while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
                if (position == text.Length || text[position++] != '"') throw ReferenceVisualPattern.Unsupported();
                return new(Kind.Regex, ReadQuoted());
            }
            if (!name && word.StartsWith("LINES:", StringComparison.Ordinal))
                return new(Kind.Lines, Range: ParseLineRange(word.AsSpan(6)));
            if (!name && (word == "NEAR" || word.StartsWith("NEAR:", StringComparison.Ordinal)))
            {
                if (word == "NEAR" && legacyDefaultNearGap is { } defaultGap) return new(Kind.Near, Gap: defaultGap);
                if (word.Length > 5 && int.TryParse(word.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var gap) &&
                    NearConditionContract.IsValidGap(gap)) return new(Kind.Near, Gap: gap);
                if (word == "NEAR")
                    throw new ReferenceExpressionDiagnostic("此条未注明词距。请在匹配选项中填写原软件的距离。", begin, word.Length,
                        code: regexOperands ? null : RuleTextDiagnosticCode.NeedGap);
                throw new ArgumentException("此条词距无效，请检查原文字，距离需为 0 至 32768。");
            }
            if (word is "NEAR" or "LIKE" or "REGEX" or "FILELIST" or "LINES" or "DOSEX" || word.StartsWith("NEAR:", StringComparison.Ordinal) ||
                word.StartsWith("LINES:", StringComparison.Ordinal))
                throw new ArgumentException("含尚不能转换的组合条件。" );
            if (regexOperands) return new(Kind.Regex, word);
            if (wildcards && word.IndexOfAny(['*', '?', '<', '>']) >= 0)
            {
                if (!name && word.Length > 1 && word[^1] == '*' && word.AsSpan(0, word.Length - 1).IndexOfAny("*?<>") < 0)
                    return new(Kind.NegativeEdgeWildcard, word[..^1]);
                if (!name && word.Length > 1 && word[0] == '*' && word[1..].All(char.IsLetterOrDigit))
                    return new(Kind.NegativeEdgeWildcard, word[1..]);
                if (!name && word.Length > 2 && word[0] == '*' && word[^1] == '*' && word[1..^1].All(char.IsLetterOrDigit))
                    return new(Kind.NegativeEdgeWildcard, word[1..^1]);
                if (!name && !word.Contains("**", StringComparison.Ordinal))
                {
                    var pattern = word.Trim('*');
                    if (LegacyWordPatternContract.IsValid(pattern))
                        return new(pattern.Length == word.Length ? Kind.BodyStar : Kind.NegativeBodyStar, pattern);
                }
                if (name) return new(Kind.NameWildcard, word);
                throw new ArgumentException(name ? "包含暂不能转换的可变文字。" : "包含 *、?、< 或 > 的可变文字，暂不能转换。" );
            }
            return new(Kind.Word, word);
        }

        private string ReadQuoted()
        {
            var literal = new System.Text.StringBuilder();
            while (position < text.Length)
            {
                var next = text[position++];
                if (next == '"')
                {
                    if (literal.Length == 0) throw Invalid();
                    return literal.ToString();
                }
                if (next == '\\')
                {
                    var start = position - 1;
                    while (position < text.Length && text[position] == '\\') position++;
                    var count = position - start;
                    if (position < text.Length && text[position] == '"')
                    {
                        // shortcut: multiple backslashes before a quote are ambiguous, until verified against the reference application.
                        if (count != 1) throw Invalid();
                        literal.Append('"'); position++; continue;
                    }
                    literal.Append('\\', count); continue;
                }
                literal.Append(next);
            }
            throw Invalid();
        }
    }

    private static ContentLineRange ParseLineRange(ReadOnlySpan<char> text)
    {
        var separator = text.IndexOfAny('-', '+');
        if (separator > 0 && int.TryParse(text[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var first) && first >= 1)
        {
            if (text[separator] == '+' && separator == text.Length - 1) return new(first);
            if (text[separator] == '-' && int.TryParse(text[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var last) && last >= first)
                return new(first, last);
        }
        throw new ArgumentException("行范围应写成 LINES:3-5 或 LINES:10+，并用括号标明条件。");
    }

    private static ArgumentException Invalid() => new("组合条件格式无效或超过限制。" );
}
