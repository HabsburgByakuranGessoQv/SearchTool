using System.Text.RegularExpressions;

namespace Search.Engine;

internal sealed class LegacyWordPattern
{
    // A variable match can inspect the same maximum span carried by hit navigation.
    internal const int MaximumSpan = 32768;
    private const string WordGap = @"[\p{L}\p{N}_]*?";
    private readonly Regex matcher;
    private readonly bool wordOnly;

    internal int? LineLength { get; }
#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
    internal string? RequiredLiteral { get; }
#endif

    internal LegacyWordPattern(string text, bool matchCase, int? lineLength)
    {
        if (text.Length is < 3 or > 256 || text[0] == '*' || text[^1] == '*' ||
            !text.Contains('*') || text.Contains("**", StringComparison.Ordinal) || text.Count(c => c == '*') > 8 ||
            text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '?' or '<' or '>'))
            throw new ArgumentException("词内可变文字条件无效。", nameof(text));
        if (lineLength is not (null or 8192 or 20480)) throw new ArgumentOutOfRangeException(nameof(lineLength));
        LineLength = lineLength;
        var parts = text.Split('*');
        var expression = string.Join(WordGap, parts.Select(Regex.Escape));
#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
        if (matchCase)
            RequiredLiteral = parts.Skip(1).Where(part => part.Length >= 3).MaxBy(part => part.Length);
#endif
        var options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
        wordOnly = text.All(c => c is '_' or '*' || char.IsLetter(c) || char.IsNumber(c));
        try { matcher = new Regex(expression, matchCase ? options : options | RegexOptions.IgnoreCase); }
        catch (NotSupportedException error) { throw new ArgumentException("词内可变文字样式过于复杂。", nameof(text), error); }
    }

    internal (int Offset, int Length) Find(string block, int start, int starts, CancellationToken token, LegacyLineWindows? windows)
    {
        while (start < starts)
        {
            token.ThrowIfCancellationRequested();
            var (nextStart, end) = windows is null ? (starts, block.Length) : windows.BoundsAt(start);
            if (start >= end) { start = nextStart; continue; }
            var matches = matcher.EnumerateMatches(block.AsSpan(0, end), start);
            if (!matches.MoveNext() || matches.Current.Index >= Math.Min(starts, nextStart))
            {
                start = nextStart;
                continue;
            }
            var match = matches.Current;
            if (match.Length <= MaximumSpan) return (match.Index, match.Length);
            // Within a word, a later start cannot finish before the earliest complete match.
            start = wordOnly ? match.Index + match.Length - MaximumSpan : match.Index + 1;
        }
        return (-1, 0);
    }
}
