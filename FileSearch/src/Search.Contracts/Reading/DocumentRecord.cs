namespace Search.Contracts;

// Old and unknown document formats are history, not proof of a current extraction layout.
public static class DocumentRecord
{
    public static bool CurrentFindProviderMatches(string previous, string current) =>
        previous == current || previous == "document" && current == "document:segments-v1";

    public static bool IsDocument(string? provider) => provider == "document" ||
        provider?.StartsWith("document:", StringComparison.Ordinal) == true;
}
