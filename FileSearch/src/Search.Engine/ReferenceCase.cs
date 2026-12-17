namespace Search.Engine;

internal static class ReferenceCase
{
    // The 8.5 matcher folds ordinary BMP letter pairs but keeps these compatibility forms distinct.
    internal static char FoldCodeUnit(char value) => value is 'K' or 'Å' or 'Ω' or 'ẞ' or 'ǅ'
        ? value : char.ToLowerInvariant(value);
}
