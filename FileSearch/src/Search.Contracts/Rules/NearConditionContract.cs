namespace Search.Contracts;

public static class NearConditionContract
{
    public const int DefaultGap = 100;
    public const int MaximumGap = 32768;

    public static bool IsValidGap(int? gap) => gap is >= 0 and <= MaximumGap;

    public static bool IsValidLegacyDefault(int? gap, bool regexOperands) => gap is null || !regexOperands && IsValidGap(gap);

    public static bool IsValidTerm(string? term) => term is { Length: >= 1 and <= 4096 } &&
        term.AsSpan().IndexOfAny('\r', '\n', '\0') < 0 && PreviewLayoutContract.WellFormed(term);
}
