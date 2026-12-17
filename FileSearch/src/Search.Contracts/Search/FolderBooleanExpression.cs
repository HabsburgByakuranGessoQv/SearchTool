using System.Text;

namespace Search.Contracts;

// Directory-only, no file lists, fuzzy matching, regex operands or changes to legacy word-list parsing.
// Mixed AND/OR at one level requires parentheses until folder-field precedence is independently verified.
internal static class FolderBooleanExpression
{
    internal static Func<string, bool> Compile(string text, bool matchCase) => new Parser(text, matchCase).Parse();
    private enum Kind { End, Word, Open, Close, And, Or, Not }
    private readonly record struct Token(Kind Kind, string Text = "");

    private sealed class Parser(string text, bool matchCase)
    {
        private int position, nodes;
        private Token? lookahead;
        private Token Next()
        {
            if (!lookahead.HasValue) lookahead = Read();
            return lookahead.Value;
        }
        private Token Take() { var value = Next(); lookahead = null; return value; }
        internal Func<string, bool> Parse()
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > FolderPathFilterContract.MaximumFragmentLength) throw Invalid();
            var result = Group(0);
            if (Next().Kind != Kind.End) throw Invalid();
            return result;
        }

        private Func<string, bool> Group(int depth)
        {
            if (depth >= 32) throw Invalid();
            var values = new List<Func<string, bool>> { Operand(depth) };
            Kind? relation = null;
            while (Next().Kind is not (Kind.End or Kind.Close))
            {
                var kind = Next().Kind;
                var nextRelation = kind == Kind.Or ? Kind.Or : Kind.And;
                if (relation is { } prior && prior != nextRelation)
                    throw new ArgumentException("目录布尔条件混用AND/OR时请用括号明确组合，未猜测优先级。");
                relation = nextRelation;
                if (kind is Kind.And or Kind.Or) Take();
                else if (kind is not (Kind.Word or Kind.Open or Kind.Not)) throw Invalid();
                values.Add(Operand(depth));
            }
            if (values.Count == 1) return values[0];
            var captured = values.ToArray();
            return relation == Kind.Or ? folder => captured.Any(value => value(folder)) : folder => captured.All(value => value(folder));
        }

        private Func<string, bool> Operand(int depth)
        {
            if (depth >= 32 || ++nodes > 256) throw Invalid();
            var token = Take();
            if (token.Kind == Kind.Not)
            { var child = Operand(depth + 1); return folder => !child(folder); }
            if (token.Kind == Kind.Open)
            {
                var child = Group(depth + 1);
                if (Take().Kind != Kind.Close) throw Invalid();
                return child;
            }
            if (token.Kind != Kind.Word || token.Text.Length == 0) throw Invalid();
            var fragment = token.Text.Replace('/', '\\');
            var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return folder => folder.Contains(fragment, comparison);
        }

        private Token Read()
        {
            while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
            if (position == text.Length) return new(Kind.End);
            var first = text[position++];
            if (first == '(') return new(Kind.Open);
            if (first == ')') return new(Kind.Close);
            if (first == '"') return new(Kind.Word, Quoted());
            var start = position - 1;
            while (position < text.Length && !char.IsWhiteSpace(text[position]) && text[position] is not ('(' or ')' or '"')) position++;
            var word = text[start..position];
            if (word == "AND") return new(Kind.And);
            if (word == "OR") return new(Kind.Or);
            if (word == "NOT") return new(Kind.Not);
            if (word is "NEAR" or "LIKE" or "REGEX" or "FILELIST" or "LINES" or "DOSEX" ||
                word.StartsWith("NEAR:", StringComparison.Ordinal) || word.StartsWith("LINES:", StringComparison.Ordinal) ||
                word.IndexOfAny(['*', '?', '<', '>', '\u201c', '\u201d']) >= 0)
                throw new ArgumentException("目录布尔子集仅支持普通词、AND/OR/NOT和括号；特殊操作或通配文字请改写，字面符号请用英文双引号。");
            return new(Kind.Word, word);
        }

        private string Quoted()
        {
            var value = new StringBuilder();
            while (position < text.Length)
            {
                var next = text[position++];
                if (next == '"') { if (value.Length == 0) throw Invalid(); return value.ToString(); }
                if (next == '\\')
                {
                    var count = 1;
                    while (position < text.Length && text[position] == '\\') { count++; position++; }
                    if (position < text.Length && text[position] == '"')
                    {
                        if (count != 1) throw new ArgumentException("引号前多个反斜杠含义尚未核对，请明确改写目录条件。");
                        value.Append('"'); position++; continue;
                    }
                    value.Append('\\', count);
                }
                else value.Append(next);
            }
            throw Invalid();
        }
        private static ArgumentException Invalid() => new("目录布尔条件格式无效，或超过32层/256节点限制。");
    }
}
