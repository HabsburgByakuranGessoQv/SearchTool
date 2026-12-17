using System.Globalization;
using System.Text;

namespace Search.Engine;

internal static class UnicodeWordCharacters
{
    // Continuous Unicode word characters, shared with content whole-word matching.
    internal static bool IsWord(Rune value) => Rune.GetUnicodeCategory(value) is
        UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or
        UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.DecimalDigitNumber or
        UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber or UnicodeCategory.NonSpacingMark or
        UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or UnicodeCategory.ConnectorPunctuation;

    internal static bool IsWord(char value) => char.IsSurrogate(value) || IsWord(new Rune(value));
}
