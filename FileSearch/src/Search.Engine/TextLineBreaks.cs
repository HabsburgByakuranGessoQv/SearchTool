namespace Search.Engine;

/// <summary>CRLF always separates lines. The options apply to standalone characters.</summary>
public readonly record struct TextLineBreaks(bool IgnoreCarriageReturn, bool IgnoreLineFeed)
{
    public bool IsSeparatorAt(ReadOnlySpan<char> text, int index, bool previousCr) => text[index] switch
    {
        '\r' => !IgnoreCarriageReturn || (index + 1 < text.Length && text[index + 1] == '\n'),
        '\n' => !IgnoreLineFeed || (index == 0 ? previousCr : text[index - 1] == '\r'),
        _ => false
    };
}
