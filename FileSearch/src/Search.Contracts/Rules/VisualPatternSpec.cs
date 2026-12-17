using System.Text.Json.Serialization;

namespace Search.Contracts;

public enum VisualPatternPartKind { Literal, Digit, LatinLetter, LatinOrDigit, HorizontalSpace, Character, LineBreak, DecimalDigit }

public sealed record VisualPatternPart(VisualPatternPartKind Kind, string Text = "", int Minimum = 1, int Maximum = 1);
public sealed record VisualPatternSpec(bool AcrossLines, VisualPatternPart[] Parts)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReferenceCase { get; init; }
}

public static class VisualPatternContract
{
    public const int MaximumParts = 12;
    public const int MaximumRepeat = 64;
    public const int MaximumWidth = 4096;

    public static VisualPatternSpec Copy(VisualPatternSpec value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Parts is not { Length: >= 1 and <= MaximumParts }) throw Invalid();
        var width = 0;
        var hasRequired = false;
        foreach (var part in value.Parts)
        {
            if (part is null || !Enum.IsDefined(part.Kind) || part.Text is null || part.Minimum < 0 ||
                part.Maximum is < 1 or > MaximumRepeat || part.Minimum > part.Maximum) throw Invalid();
            if (part.Kind == VisualPatternPartKind.Literal)
            {
                if (part.Text is not { Length: >= 1 and <= 256 } || part.Text.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0 ||
                    !PreviewLayoutContract.WellFormed(part.Text)) throw Invalid();
            }
            else if (part.Text.Length != 0 || part.Kind == VisualPatternPartKind.LineBreak && !value.AcrossLines) throw Invalid();
            width += MaximumPartWidth(part);
            hasRequired |= part.Minimum > 0;
        }
        if (!hasRequired || width > MaximumWidth) throw Invalid();
        return value with { Parts = value.Parts.ToArray() };
    }

    public static int MaximumPartWidth(VisualPatternPart part) => part.Maximum * (part.Kind switch
    {
        VisualPatternPartKind.Literal => part.Text.Length,
        VisualPatternPartKind.LineBreak or VisualPatternPartKind.Character => 2,
        _ => 1
    });

    public static VisualPatternSpec CopyLegacy(VisualPatternSpec value)
    {
        value = Copy(value);
        if (value.AcrossLines || value.Parts.Any(part => part.Kind is not (VisualPatternPartKind.Literal or VisualPatternPartKind.Digit or VisualPatternPartKind.DecimalDigit) ||
            part.Kind == VisualPatternPartKind.Literal && part.Text.Length != 1 && part is not { Minimum: 1, Maximum: 1 }))
            throw new ArgumentException("旧词表样式只支持固定文字和数字；重复次数只能用于单个固定字符或数字。");
        return value;
    }

    private static ArgumentException Invalid() => new("请填写有效的样式片段和数量，并至少保留一个必填片段。");
}
