namespace Search.Contracts;

// Internal transfer records are provisional until the complete transfer receipt is verified.
public sealed record ReportEvidenceRequest(HitNavigationRequest Navigation, bool IncludeSource = false);

public sealed record ReportEvidenceRecord(bool Reset, long Offset = 0, int Length = 0, ulong Roots = 0,
    string? Word = null, long ContextOffset = 0, string? Context = null, ReportEvidenceAlternative? Alternative = null,
    string? Location = null, byte[]? Source = null, ReportSourceRange[]? Ranges = null);

public sealed record ReportEvidenceAlternative(long Offset, int Length, ulong Roots, string Word, long ContextOffset, string Context,
    string? Location = null);

public sealed record ReportSourceRange(long Offset, int Length);
