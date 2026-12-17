using System.Globalization;
using System.Text;
using Search.Contracts;

namespace Search.Application;

internal static class ReferenceVisualPattern
{
    private const string Metacharacters = @".^$*+?()[]{}|\";
    private const string AsciiDigit = "[0-9]";
    private const string DecimalDigit = @"\d";

    internal static VisualPatternSpec Parse(string expression, bool referenceCase)
    {
        var parts = new List<VisualPatternPart>();
        var literal = new StringBuilder();
        var position = 0;
        while (position < expression.Length)
        {
            var start = position;
            var symbol = expression[position++];
            var kind = VisualPatternPartKind.Literal;
            string text;
            if (symbol == '[' && expression.AsSpan(start).StartsWith(AsciiDigit, StringComparison.Ordinal))
            {
                position = start + AsciiDigit.Length;
                kind = VisualPatternPartKind.Digit;
                text = "";
            }
            else if (symbol == '\\' && position < expression.Length && expression[position] == 'd')
            {
                position++;
                kind = VisualPatternPartKind.DecimalDigit;
                text = "";
            }
            else if (symbol == '\\' && position < expression.Length && expression[position] == 't')
            {
                position++;
                text = "\t";
            }
            else if (symbol == '\\' && position < expression.Length && IsEscapable(expression[position]))
                text = expression[position++].ToString();
            else
            {
                if (Metacharacters.Contains(symbol)) throw Unsupported();
                if (char.IsHighSurrogate(symbol) && position < expression.Length && char.IsLowSurrogate(expression[position])) position++;
                text = expression[start..position];
            }

            var (minimum, maximum) = ReadCount(expression, ref position);
            if (maximum == 0)
            {
                if (minimum != 0) throw Unsupported();
                continue;
            }
            if (text.Length > 1 && (minimum, maximum) != (1, 1)) throw Unsupported();
            if (kind == VisualPatternPartKind.Literal && (minimum, maximum) == (1, 1))
            {
                if (literal.Length + text.Length > 256) FlushLiteral();
                literal.Append(text);
            }
            else
            {
                FlushLiteral();
                parts.Add(new(kind, text, minimum, maximum));
            }
        }
        FlushLiteral();
        return VisualPatternContract.CopyLegacy(new(false, parts.ToArray()) { ReferenceCase = referenceCase });

        void FlushLiteral()
        {
            if (literal.Length == 0) return;
            parts.Add(new(VisualPatternPartKind.Literal, literal.ToString()));
            literal.Clear();
        }
    }

    internal static string Write(VisualPatternSpec pattern)
    {
        pattern = VisualPatternContract.CopyLegacy(pattern);
        var expression = new StringBuilder();
        foreach (var part in pattern.Parts)
        {
            if (part.Kind == VisualPatternPartKind.Digit) expression.Append(AsciiDigit);
            else if (part.Kind == VisualPatternPartKind.DecimalDigit) expression.Append(DecimalDigit);
            else
            {
                foreach (var symbol in part.Text)
                {
                    if (symbol == '\t') { expression.Append(@"\t"); continue; }
                    if (IsEscapable(symbol)) expression.Append('\\');
                    expression.Append(symbol);
                }
            }
            if (part is { Minimum: 1, Maximum: 1 }) continue;
            expression.Append(part.Minimum == part.Maximum
                ? string.Create(CultureInfo.InvariantCulture, $"{{{part.Minimum}}}")
                : string.Create(CultureInfo.InvariantCulture, $"{{{part.Minimum},{part.Maximum}}}"));
        }
        return expression.ToString();
    }

    private static (int Minimum, int Maximum) ReadCount(string expression, ref int position)
    {
        if (position == expression.Length) return (1, 1);
        if (expression[position] == '?') { position++; return (0, 1); }
        if (expression[position] != '{') return (1, 1);
        var close = expression.IndexOf('}', position + 1);
        if (close < 0) throw Unsupported();
        var values = expression.AsSpan(position + 1, close - position - 1);
        position = close + 1;
        var comma = values.IndexOf(',');
        if (comma < 0)
        {
            var count = Number(values);
            return (count, count);
        }
        return (Number(values[..comma]), Number(values[(comma + 1)..]));
    }

    private static int Number(ReadOnlySpan<char> value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count <= VisualPatternContract.MaximumRepeat
            ? count : throw Unsupported();

    private static bool IsEscapable(char symbol) => Metacharacters.Contains(symbol);

    internal static ArgumentException Unsupported() =>
        new("旧样式目前可转换固定文字、数字片段和明确的次数范围。此条目的其他写法请保留原文核对。");
}
