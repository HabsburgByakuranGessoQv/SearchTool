using System.Text;
using Search.Contracts;

namespace Search.Application;

/// <summary>Converts the documented name-list operators into the same frozen visual name-condition tree.</summary>
public static class NameListExpressions
{
    public static NameCondition Resolve(LoadedWordList list, WordListReference reference)
    {
        ArgumentNullException.ThrowIfNull(list);
        reference = WordListContract.CopyReference(reference);
        var source = WordListContract.CopySnapshot(list.Source, reference);
        if (list.Entries is null || list.Entries.Length is < 1 or > 64 || source.Entries != list.Entries.Length)
            throw new ArgumentException("名称词表最多64行，且来源记录必须与词表一致。");
        var result = new NameCondition[list.Entries.Length];
        var budget = new Budget();
        var characters = 0;
        var previousLine = 0;
        for (var index = 0; index < result.Length; index++)
        {
            var entry = list.Entries[index];
            if (entry is null || entry.Line <= previousLine) throw new ArgumentException("名称词表的行号无效。");
            if (entry.Text is null || entry.Text.Length is < 1 or > 1024 || (characters += entry.Text.Length) > 8192)
                throw new ArgumentException($"词表第{entry.Line}行的文字或总长度无效。");
            previousLine = entry.Line;
            try
            {
                result[index] = new Parser(entry.Text, reference.MatchWholeName).Read();
                budget.Add(result[index], 2);
            }
            catch (ArgumentException error)
            {
                throw new ArgumentException($"词表第{entry.Line}行的名称条件无法使用：{error.Message}", error);
            }
        }
        return NameConditions.Copy(new NameCondition
        {
            Type = NameConditionType.Any, Children = result, WordList = reference, WordListSource = source
        });
    }

    private sealed class Budget
    {
        private int nodes = 1, parts, characters;
        internal void Add(NameCondition condition, int depth)
        {
            if (depth > 8 || ++nodes > 128 || condition.Parts.Length > 64 || condition.Children.Length > 64 ||
                (parts += condition.Parts.Length) > 256 ||
                (characters += condition.Text.Length + condition.Parts.Sum(part => part.Text.Length)) > 8192)
                throw new ArgumentException("组合条件过多，请缩小名称词表。");
            foreach (var child in condition.Children) Add(child, depth + 1);
        }
    }

    private sealed class Parser(string text, bool matchWholeName)
    {
        private int offset;

        internal NameCondition Read()
        {
            var condition = Pipe();
            if (offset != text.Length) throw Invalid();
            return condition;
        }

        // Semicolon alternatives bind tighter than colon AND; pipe joins complete AND branches.
        private NameCondition Pipe()
        {
            var children = new List<NameCondition> { And() };
            while (Take('|')) children.Add(And());
            return Group(NameConditionType.Any, children);
        }

        private NameCondition And()
        {
            var children = new List<NameCondition> { Term() };
            while (Take(':')) children.Add(Term());
            return Group(NameConditionType.All, children);
        }

        private NameCondition Term()
        {
            var negate = text.AsSpan(offset).StartsWith("NOT:", StringComparison.OrdinalIgnoreCase);
            if (negate) offset += 4;
            var child = Alternatives();
            return negate ? new() { Type = NameConditionType.Not, Children = [child] } : child;
        }

        private NameCondition Alternatives()
        {
            var children = new List<NameCondition> { Atom() };
            while (Take(';')) children.Add(Atom());
            return Group(NameConditionType.Any, children);
        }

        private NameCondition Atom()
        {
            if (text.AsSpan(offset).StartsWith("NOT:", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请把 NOT: 放在每个同时条件的开头，不要嵌套或夹在分号列表中。");
            var start = offset;
            var quoted = false;
            while (offset < text.Length)
            {
                var character = text[offset];
                if (character == '"') quoted = !quoted;
                if (!quoted && (character is ';' or ':' or '|'))
                {
                    var prefix = text.AsSpan(start, offset - start);
                    var drive = character == ':' && offset + 1 < text.Length && (text[offset + 1] is '\\' or '/') &&
                        (prefix.Length == 1 && char.IsAsciiLetter(prefix[0]) || prefix.Length == 2 && prefix[0] == '<' && char.IsAsciiLetter(prefix[1]));
                    if (!drive) break;
                }
                offset++;
            }
            if (quoted) throw new ArgumentException("双引号没有闭合。");
            var value = text[start..offset];
            var fromStart = false;
            var toEnd = false;
            Anchors();
            var wholeWords = value.StartsWith('"') && value.EndsWith('"') && value.Length >= 2;
            if (wholeWords) { value = value[1..^1]; Anchors(); }
            if (value.Length == 0 || value.IndexOfAny(['"', '<', '>']) >= 0)
                throw new ArgumentException("条件不能为空；引号须包住一个完整条件，开头和结尾符号只能放在两端。");
            if (value == "*.")
            {
                if (wholeWords) throw new ArgumentException("无扩展名条件 *. 不需要双引号。");
                return new() { Type = NameConditionType.NoExtension };
            }
            fromStart |= matchWholeName; toEnd |= matchWholeName;
            if (value.IndexOfAny(['*', '?']) < 0)
                return new()
                {
                    Type = fromStart && toEnd ? NameConditionType.Equals : fromStart ? NameConditionType.StartsWith :
                        toEnd ? NameConditionType.EndsWith : NameConditionType.Contains,
                    Text = value, WholeWords = wholeWords
                };
            var parts = new List<NamePart>();
            var literal = new StringBuilder();
            foreach (var character in value)
            {
                if (character is '*' or '?')
                {
                    Flush();
                    parts.Add(new() { Type = character == '*' ? NamePartType.AnyText : NamePartType.OneCharacter });
                }
                else literal.Append(character);
            }
            Flush();
            if (parts.Count > 64) throw new ArgumentException("一个可变样式最多64段，请缩小条件。");
            return new() { Type = NameConditionType.Pattern, Parts = parts.ToArray(), FromStart = fromStart, ToEnd = toEnd, WholeWords = wholeWords };

            void Anchors()
            {
                if (value.StartsWith('<')) { if (fromStart) throw Invalid(); fromStart = true; value = value[1..]; }
                if (value.EndsWith('>')) { if (toEnd) throw Invalid(); toEnd = true; value = value[..^1]; }
            }
            void Flush()
            {
                if (literal.Length == 0) return;
                parts.Add(new() { Type = NamePartType.Text, Text = literal.ToString() }); literal.Clear();
            }
        }

        private bool Take(char character)
        {
            if (offset >= text.Length || text[offset] != character) return false;
            offset++; return true;
        }
        private static NameCondition Group(NameConditionType type, List<NameCondition> children)
        {
            if (children.Count > 64) throw new ArgumentException("一个分组最多64个条件。");
            return children.Count == 1 ? children[0] : new() { Type = type, Children = children.ToArray() };
        }
        private static ArgumentException Invalid() => new("名称表达式无效，请检查分组分隔符和两端符号。");
    }
}
