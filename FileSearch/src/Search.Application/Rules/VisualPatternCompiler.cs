using System.Globalization;
using System.Text.RegularExpressions;
using Search.Contracts;
using Search.Engine;

namespace Search.Application;

internal static class VisualPatternCompiler
{
    internal static PatternDefinition Compile(VisualPatternSpec pattern) =>
        new PatternDefinition(string.Concat(pattern.Parts.Select(part => CompilePart(part, referenceCase: false))),
            pattern.Parts.Sum(VisualPatternContract.MaximumPartWidth),
            pattern.ReferenceCase ? string.Concat(pattern.Parts.Select(part => CompilePart(part, referenceCase: true))) : null)
#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
        { RequiredLiteral = RequiredLiteral(pattern) }
#endif
        ;

#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
    // The validated source is a concatenation, not an arbitrary regex.
    // A required literal following a variable-width prefix is a necessary
    // substring; avoid duplicating the engine's fixed-position filters.
    private static string? RequiredLiteral(VisualPatternSpec pattern)
    {
        string? required = null;
        var variablePrefix = false;
        foreach (var part in pattern.Parts)
        {
            if (variablePrefix && part.Kind == VisualPatternPartKind.Literal &&
                part.Minimum > 0 && part.Text.Length >= 3 &&
                (required is null || part.Text.Length > required.Length))
                required = part.Text;
            variablePrefix |= part.Minimum != part.Maximum || part.Kind == VisualPatternPartKind.Character;
        }
        return required;
    }
#endif

    private static string CompilePart(VisualPatternPart part, bool referenceCase)
    {
        var atom = part.Kind switch
        {
            VisualPatternPartKind.Literal => Regex.Escape(referenceCase ? FoldLiteral(part.Text) : part.Text),
            VisualPatternPartKind.Digit => "[0-9]",
            // The reference digit class matched BMP decimal digits in the staged replay.
            VisualPatternPartKind.DecimalDigit => @"\p{Nd}",
            VisualPatternPartKind.LatinLetter => "(?-i:[A-Za-z])",
            VisualPatternPartKind.LatinOrDigit => "(?-i:[A-Za-z0-9])",
            VisualPatternPartKind.HorizontalSpace => @"[ \t]",
            VisualPatternPartKind.Character => @"(?:[\uD800-\uDBFF][\uDC00-\uDFFF]|[^\uD800-\uDFFF\n])",
            VisualPatternPartKind.LineBreak => @"\n",
            _ => throw new ArgumentOutOfRangeException(nameof(part))
        };
        return part is { Minimum: 1, Maximum: 1 } ? atom :
            string.Create(CultureInfo.InvariantCulture, $"(?:{atom}){{{part.Minimum},{part.Maximum}}}");
    }

    private static string FoldLiteral(string text) => string.Create(text.Length, text, static (result, literal) =>
    {
        for (var index = 0; index < result.Length; index++)
            result[index] = ReferenceCase.FoldCodeUnit(literal[index]);
    });
}
