using System.Globalization;
using System.Text;

namespace Search.Engine;

public enum PinyinNameMode { FullAndInitials, Full, Initials }

public sealed class PinyinNameLimitException : InvalidOperationException
{
    public PinyinNameLimitException() : base("拼音名称条件超过本次计算限额，不能据此判为不匹配。") { }
}

/// <summary>
/// Matches literal names first, then full pinyin or initials using a bounded automaton.
/// Alternative character readings never expand into a Cartesian list of full filenames.
/// Only the final name component is searched; body content and parent paths are excluded.
/// </summary>
public sealed class CompiledPinyinName
{
    public const int MaximumQueryLength = 256, MaximumNameLength = 32768;
    private const int MaximumTransitions = 4_000_000;
    private readonly string original, query;
    private readonly int[] failure;
    private readonly IPinyinReadings? lexicon;
    private readonly PinyinNameMode mode;
    private readonly bool phonetic;

    private CompiledPinyinName(string original, string query, PinyinNameMode mode, IPinyinReadings? lexicon)
    {
        this.original = original; this.query = query; this.mode = mode; this.lexicon = lexicon;
        phonetic = query.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-');
        failure = new int[query.Length];
        for (var index = 1; index < query.Length; index++)
        {
            var previous = failure[index - 1];
            while (previous > 0 && query[index] != query[previous]) previous = failure[previous - 1];
            if (query[index] == query[previous]) previous++;
            failure[index] = previous;
        }
    }
    public static CompiledPinyinName Compile(string text, PinyinNameMode mode = PinyinNameMode.FullAndInitials,
        IPinyinReadings? lexicon = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!Enum.IsDefined(mode) || text.Length is 0 or > 1024 || !WellFormed(text)) throw new ArgumentException("拼音名称条件无效。");
        var query = Normalize(text, separators: true);
        if (query.Length is 0 or > MaximumQueryLength) throw new ArgumentException("拼音名称条件最多 256 个字符。");
        return new(text, query, mode, lexicon);
    }
    public bool IsMatch(string fileName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileName); cancellationToken.ThrowIfCancellationRequested();
        if (fileName.Length > MaximumNameLength) throw new PinyinNameLimitException();
        var name = fileName.AsSpan(fileName.LastIndexOfAny(['/', '\\']) + 1);
        if (name.Contains(original.AsSpan(), StringComparison.OrdinalIgnoreCase)) return true;
        if (!phonetic) return false; // Literal Unicode queries still work without transliterating body text.
        var source = lexicon ?? UnihanPinyinReadings.Instance;
        var transitions = 0;
        return mode != PinyinNameMode.Initials && Match(name, source, initials: false, ref transitions, cancellationToken) ||
            mode != PinyinNameMode.Full && Match(name, source, initials: true, ref transitions, cancellationToken);
    }
    private bool Match(ReadOnlySpan<char> name, IPinyinReadings source, bool initials, ref int transitions, CancellationToken token)
    {
        Span<bool> buffer = stackalloc bool[query.Length * 2]; buffer.Clear();
        var current = buffer[..query.Length]; var next = buffer[query.Length..]; current[0] = true;
        foreach (var character in name.EnumerateRunes())
        {
            token.ThrowIfCancellationRequested(); next.Clear(); next[0] = true;
            var alternatives = source.GetReadings(character);
            if (alternatives.Count > 32) throw new PinyinNameLimitException();
            if (alternatives.Count == 0)
            {
                var literal = Normalize(character.ToString(), separators: false);
                if (literal.Length > 0 && literal.All(value => value <= 127))
                {
                    for (var state = 0; state < current.Length; state++)
                    {
                        if (!current[state]) continue;
                        if (Consume(literal.AsSpan(), state, ref transitions, out var ending)) return true;
                        next[ending] = true;
                    }
                }
            }
            else
            {
                foreach (var syllable in alternatives)
                {
                    if (syllable.Length is < 1 or > 8 || syllable.Any(value => value is < 'a' or > 'z'))
                        throw new InvalidOperationException("拼音字表提供了无效读音。");
                    var value = syllable.AsSpan(0, initials ? 1 : syllable.Length);
                    for (var state = 0; state < current.Length; state++)
                    {
                        if (!current[state]) continue;
                        if (Consume(value, state, ref transitions, out var ending)) return true;
                        next[ending] = true;
                    }
                }
            }
            var swap = current; current = next; next = swap;
        }
        return false;
    }
    private bool Consume(ReadOnlySpan<char> value, int state, ref int transitions, out int ending)
    {
        foreach (var character in value)
        {
            if (++transitions > MaximumTransitions) throw new PinyinNameLimitException();
            while (state > 0 && query[state] != character) state = failure[state - 1];
            if (query[state] == character) state++;
            if (state == query.Length) { ending = 0; return true; }
        }
        ending = state; return false;
    }
    private static string Normalize(string value, bool separators)
    {
        var text = value.Normalize(NormalizationForm.FormD).ToLowerInvariant();
        var result = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (character == '\u0308' && result.Length > 0 && result[^1] == 'u')
            { result[^1] = 'v'; continue; }
            if (character == ':' && result.Length > 0 && result[^1] == 'u')
            { result[^1] = 'v'; continue; }
            if (CharUnicodeInfo.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark or
                UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark) continue;
            if (separators && (char.IsWhiteSpace(character) || character is '\'' or '’')) continue;
            result.Append(character);
        }
        return result.ToString();
    }
    private static bool WellFormed(string text)
    {
        for (var index = 0; index < text.Length; index++)
            if (char.IsSurrogate(text[index]) && (!char.IsHighSurrogate(text[index]) ||
                ++index >= text.Length || !char.IsLowSurrogate(text[index]))) return false;
        return true;
    }
}
