namespace Search.CoreHost;

internal static class ReportOrdinalWords
{
    internal sealed record Group(int Hash, int First);

    internal static Group[] Classify(string[]? words, CancellationToken token)
    {
        if (words is null || words.Length is < 1 or > 64)
            throw new ArgumentException("关键词分组输入数量无效。");

        var comparer = StringComparer.OrdinalIgnoreCase;
        var groups = new Dictionary<string, Group>(comparer);
        var result = new Group[words.Length];
        var length = 0;
        for (var index = 0; index < words.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var word = words[index];
            if (word is null || word.Length is < 1 or > 32768 || (length += word.Length) > 65536)
                throw new ArgumentException("关键词分组输入过长或为空。");
            if (!groups.TryGetValue(word, out var group))
            {
                group = new Group(comparer.GetHashCode(word), index);
                groups.Add(word, group);
            }
            result[index] = group;
        }
        return result;
    }
}
