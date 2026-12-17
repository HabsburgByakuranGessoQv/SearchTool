using System.Buffers;
using System.Text;

namespace Search.Engine;

public enum NameExpressionKind { Contains, StartsWith, EndsWith, Equals, Pattern, NoExtension, All, Any, Not }
public enum NameSegmentKind { Text, AnyText, OneCharacter, LegacyCharacter, LegacyWordStart, LegacyWordEnd }
public sealed record NameSegment(NameSegmentKind Kind, string Text = "");
public sealed record NameExpression(NameExpressionKind Kind)
{
    public string Text { get; init; } = "";
    public NameSegment[] Parts { get; init; } = [];
    public NameExpression[] Children { get; init; } = [];
    public bool FromStart { get; init; }
    public bool ToEnd { get; init; }
    public bool WholeWords { get; init; }
}

/// <summary>Immutable, reusable filename/path predicates with bounded, non-backtracking patterns.</summary>
public sealed class CompiledNameCondition
{
    private readonly Node root;
    private readonly StringComparison comparison;

    private CompiledNameCondition(Node root, bool matchCase)
    {
        this.root = root;
        comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    }

    public static CompiledNameCondition Compile(NameExpression expression, bool matchCase = false)
    {
        var nodes = 0;
        var parts = 0;
        var characters = 0;
        return new(Build(expression, 1, ref nodes, ref parts, ref characters), matchCase);
    }

    public bool IsMatch(string value, CancellationToken cancellationToken = default) =>
        IsMatch(value, FileName(value), cancellationToken);

    public bool IsMatch(string value, string fileName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(fileName);
        cancellationToken.ThrowIfCancellationRequested();
        return root.Matches(value, fileName, comparison, cancellationToken);
    }

    private static Node Build(NameExpression expression, int depth, ref int nodes, ref int parts, ref int characters)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (depth > 8 || ++nodes > 768 || !Enum.IsDefined(expression.Kind) || expression.Text is null ||
            expression.Children is null || expression.Parts is null)
            throw Invalid();
        var children = expression.Children;
        var segments = expression.Parts;
        if (children.Length > 64 || segments.Length > 64 || (parts += segments.Length) > 384) throw Invalid();
        AddText(expression.Text, ref characters);
        var group = expression.Kind is NameExpressionKind.All or NameExpressionKind.Any or NameExpressionKind.Not;
        if (group)
        {
            if (expression.Text.Length != 0 || segments.Length != 0 || children.Length == 0 ||
                expression.Kind == NameExpressionKind.Not && children.Length != 1 ||
                expression.FromStart || expression.ToEnd || expression.WholeWords) throw Invalid();
        }
        else if (children.Length != 0) throw Invalid();
        if (expression.Kind == NameExpressionKind.Pattern)
        {
            if (expression.Text.Length != 0 || !segments.Any(segment => segment?.Kind is NameSegmentKind.Text or
                NameSegmentKind.AnyText or NameSegmentKind.OneCharacter or NameSegmentKind.LegacyCharacter)) throw Invalid();
        }
        else if (!group)
        {
            if (segments.Length != 0 || expression.FromStart || expression.ToEnd) throw Invalid();
            if (expression.Kind == NameExpressionKind.NoExtension)
            {
                if (expression.Text.Length != 0 || expression.WholeWords) throw Invalid();
            }
            else if (expression.Text.Length == 0) throw Invalid();
        }
        var tokens = new List<Token>();
        var adjacentText = new StringBuilder();
        var legacyWidth = segments.Any(segment => segment?.Kind is NameSegmentKind.LegacyCharacter or
            NameSegmentKind.LegacyWordStart or NameSegmentKind.LegacyWordEnd);
        foreach (var segment in segments)
        {
            if (segment is null || !Enum.IsDefined(segment.Kind) || segment.Text is null) throw Invalid();
            AddText(segment.Text, ref characters);
            if (segment.Kind == NameSegmentKind.Text)
            {
                if (segment.Text.Length == 0) throw Invalid();
                adjacentText.Append(segment.Text);
            }
            else
            {
                if (segment.Text.Length != 0) throw Invalid();
                FlushText();
                tokens.Add(new(segment.Kind, "", 0, 0));
            }
        }
        FlushText();
        var compiledChildren = new Node[children.Length];
        for (var i = 0; i < children.Length; i++)
            compiledChildren[i] = Build(children[i], depth + 1, ref nodes, ref parts, ref characters);
        return new(expression.Kind, expression.Text, tokens.ToArray(), compiledChildren,
            expression.FromStart, expression.ToEnd, expression.WholeWords, legacyWidth);

        void FlushText()
        {
            var text = adjacentText.ToString();
            adjacentText.Clear();
            for (var offset = 0; offset < text.Length;)
            {
                var length = ScalarLength(text, offset);
                var legacyFold = legacyWidth && length == 2 ? Rune.ToLowerInvariant(new Rune(text[offset], text[offset + 1])) : default;
                tokens.Add(new(NameSegmentKind.Text, text, offset, length, legacyFold));
                offset += length;
            }
        }
    }

    private static void AddText(string text, ref int characters)
    {
        if (text.Length > 1024 || (characters += text.Length) > 8192) throw Invalid();
    }

    private static ArgumentException Invalid() => new("名称条件无效或超过限制。");
    private static int ScalarLength(string value, int offset) => char.IsHighSurrogate(value[offset]) &&
        offset + 1 < value.Length && char.IsLowSurrogate(value[offset + 1]) ? 2 : 1;
    private static bool ScalarBoundary(string value, int offset) => offset == 0 || offset == value.Length ||
        !char.IsHighSurrogate(value[offset - 1]) || !char.IsLowSurrogate(value[offset]);
    private static string FileName(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value[(value.LastIndexOfAny(['/', '\\']) + 1)..];
    }

    private static bool BeforeIsWord(string value, int offset)
    {
        if (offset == 0) return false;
        var last = value[offset - 1];
        return char.IsLowSurrogate(last) && offset >= 2 && char.IsHighSurrogate(value[offset - 2])
            ? UnicodeWordCharacters.IsWord(new Rune(value[offset - 2], last)) : UnicodeWordCharacters.IsWord(last);
    }

    private static bool AfterIsWord(string value, int offset)
    {
        if (offset == value.Length) return false;
        return ScalarLength(value, offset) == 2
            ? UnicodeWordCharacters.IsWord(new Rune(value[offset], value[offset + 1])) : UnicodeWordCharacters.IsWord(value[offset]);
    }

    private static bool IsLegacyWordUnit(char value) => value == '_' || char.IsLetterOrDigit(value);

    private readonly record struct Token(NameSegmentKind Kind, string Text, int Offset, int Length, Rune LegacyFold = default);

    private sealed record Node(NameExpressionKind Kind, string Text, Token[] Tokens, Node[] Children,
        bool FromStart, bool ToEnd, bool WholeWords, bool LegacyWidth)
    {
        internal bool Matches(string value, string fileName, StringComparison comparison, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (Kind)
            {
                case NameExpressionKind.All:
                    foreach (var child in Children)
                        if (!child.Matches(value, fileName, comparison, cancellationToken)) return false;
                    return true;
                case NameExpressionKind.Any:
                    foreach (var child in Children)
                        if (child.Matches(value, fileName, comparison, cancellationToken)) return true;
                    return false;
                case NameExpressionKind.Not:
                    return !Children[0].Matches(value, fileName, comparison, cancellationToken);
                case NameExpressionKind.NoExtension:
                    return !Path.HasExtension(fileName);
                case NameExpressionKind.Pattern:
                    return MatchesPattern(value, comparison, cancellationToken);
                default:
                    return MatchesLiteral(value, comparison, cancellationToken);
            }
        }

        private bool MatchesLiteral(string value, StringComparison comparison, CancellationToken cancellationToken)
        {
            if (Text.Length > value.Length) return false;
            if (Kind == NameExpressionKind.Equals)
                return value.AsSpan().Equals(Text.AsSpan(), comparison);
            if (Kind == NameExpressionKind.StartsWith) return At(0);
            if (Kind == NameExpressionKind.EndsWith) return At(value.Length - Text.Length);
            for (var offset = 0; offset <= value.Length - Text.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var found = value.IndexOf(Text, offset, comparison);
                if (found < 0) return false;
                if (At(found)) return true;
                offset = found + 1;
            }
            return false;

            bool At(int offset) => ScalarBoundary(value, offset) && ScalarBoundary(value, offset + Text.Length) &&
                value.AsSpan(offset, Text.Length).Equals(Text.AsSpan(), comparison) &&
                (!WholeWords || !BeforeIsWord(value, offset) && !AfterIsWord(value, offset + Text.Length));
        }

        private bool MatchesPattern(string value, StringComparison comparison, CancellationToken cancellationToken)
        {
            var count = Tokens.Length + 1;
            var size = count * (LegacyWidth ? 3 : 2);
            bool[]? rented = null;
            Span<bool> states = Tokens.Length <= 256 ? stackalloc bool[size] :
                (rented = ArrayPool<bool>.Shared.Rent(size)).AsSpan(0, size);
            states.Clear();
            var current = states[..count];
            var next = states.Slice(count, count);
            // Imported symbols use old UTF-16 positions. Preserve whole-scalar literal transitions in the same pattern.
            var afterNext = states[(2 * count)..];
            try
            {
                for (var offset = 0; ;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var scalarStart = !LegacyWidth || ScalarBoundary(value, offset);
                    if ((!FromStart || offset == 0) && (!WholeWords || scalarStart && !BeforeIsWord(value, offset))) current[0] = true;
                    // A left-to-right closure handles zero-length stars and word boundaries in one pass.
                    for (var i = 0; i < Tokens.Length; i++)
                    {
                        if (!current[i]) continue;
                        var empty = Tokens[i].Kind switch
                        {
                            NameSegmentKind.AnyText => true,
                            NameSegmentKind.LegacyWordStart => offset == 0 || !IsLegacyWordUnit(value[offset - 1]),
                            NameSegmentKind.LegacyWordEnd => offset == value.Length || !IsLegacyWordUnit(value[offset]),
                            _ => false
                        };
                        if (empty) current[i + 1] = true;
                    }
                    if (current[^1] && (!ToEnd || offset == value.Length) && (!WholeWords || scalarStart && !AfterIsWord(value, offset))) return true;
                    if (offset == value.Length) return false;
                    var length = ScalarLength(value, offset);
                    for (var i = 0; i < Tokens.Length; i++)
                    {
                        if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                        if (!current[i]) continue;
                        var token = Tokens[i];
                        if (token.Kind == NameSegmentKind.AnyText) next[i] = true;
                        else if (token.Kind == NameSegmentKind.LegacyCharacter) next[i + 1] = true;
                        else if (token.Kind is NameSegmentKind.LegacyWordStart or NameSegmentKind.LegacyWordEnd) continue;
                        else if (scalarStart && (token.Kind == NameSegmentKind.OneCharacter || MatchesPatternText(token, value, offset, length, comparison)))
                        {
                            if (LegacyWidth && length == 2) afterNext[i + 1] = true;
                            else next[i + 1] = true;
                        }
                    }
                    var previous = current;
                    current = next;
                    if (LegacyWidth)
                    {
                        next = afterNext;
                        afterNext = previous;
                        offset++;
                    }
                    else
                    {
                        next = previous;
                        offset += length;
                    }
                    previous.Clear();
                }
            }
            finally { if (rented is not null) ArrayPool<bool>.Shared.Return(rented, clearArray: true); }
        }

        private bool MatchesPatternText(Token token, string value, int offset, int length, StringComparison comparison)
        {
            if (length != token.Length) return false;
            if (!LegacyWidth || comparison == StringComparison.Ordinal)
                return value.AsSpan(offset, length).Equals(token.Text.AsSpan(token.Offset, length), comparison);
            if (length == 1) return ReferenceCase.FoldCodeUnit(value[offset]) == ReferenceCase.FoldCodeUnit(token.Text[token.Offset]);
            // The old filename search folds a supplementary literal in the expression, but not its two units in the filename.
            return new Rune(value[offset], value[offset + 1]) == token.LegacyFold;
        }
    }
}
