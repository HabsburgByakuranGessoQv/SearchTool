namespace Search.Contracts;

// Separate from ordinary content evidence: old report records and consumers
// retain their format. Every record is provisional until its receipt succeeds.
public sealed record ReportTermEvidenceRecord(string Kind, int Slot = -1, ReportConfiguredTerm? Definition = null,
    ReportEvidenceRecord? Position = null, long Offset = 0, int Length = 0, ulong Roots = 0, string? Word = null, int Version = 1);

public sealed record ReportConfiguredTerm(string Text, string Kind, bool MatchCase, bool WholeWords, int? MaximumEdits,
    int? LegacyLikeProfile, string? VisualExpression, string? ReferenceCaseExpression, int? LegacyLineLength, int? FirstLine, int? LastLine);

public static class ReportTermEvidenceContract
{
    public const int Version = 1;
    public const long MaximumBytes = 512L * 1024 * 1024;
    public const int MaximumTerms = 1024;
}

