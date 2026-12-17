using System.Text;

namespace Search.Client;

/// <summary>Opt-in mixed input only. Existing path fields never call this tokenizer.</summary>
public static class LocationExpressionTokenizer
{
    public const int MaximumCharacters = 32768;
    public const int MaximumItems = 128;

    public static string[] Split(string expression)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);
        if (expression.Length > MaximumCharacters || expression.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t')))
            throw new ArgumentException("混合位置表达式过长或包含无效控制字符。");
        var result = new List<string>(); var item = new StringBuilder(); var quoted = false;
        foreach (var character in expression)
        {
            if (character == '"')
            {
                // Backslash+quote has incompatible path/boolean/regex interpretations. Do not guess.
                if (item.Length != 0 && item[^1] == '\\')
                    throw new ArgumentException("混合表达式的引号紧接反斜杠，含义不明确；请去掉路径末尾分隔符，或改用独立目录条件编辑器。");
                quoted = !quoted;
            }
            if (character is '\r' or '\n')
            {
                if (quoted) throw new ArgumentException("引号中的位置表达式不能跨行。");
                Finish(); continue;
            }
            if (character == ';' && !quoted) { Finish(); continue; }
            item.Append(character);
        }
        if (quoted) throw new ArgumentException("混合位置表达式的引号未闭合。");
        Finish();
        if (result.Count == 0) throw new ArgumentException("请填写至少一个位置或过滤条件。");
        return result.ToArray();

        void Finish()
        {
            var value = item.ToString().Trim(); item.Clear();
            if (value.Length == 0) return;
            if (result.Count == MaximumItems) throw new ArgumentException("混合位置表达式超过128项，未截断采用。");
            result.Add(value);
        }
    }
}
