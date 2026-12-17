namespace Search.Application;

// Optional, session-scoped evidence from the current reader invocation only.
// It does not prove original-line identity, whole-file coverage, or cache validity.
internal interface IConfirmedSpreadsheetUnits
{
    bool HasConfirmedEmittedUnits { get; }
    // One kind per frozen match range; unavailable after the session ends.
    IReadOnlyList<string> ConfirmedUnitKinds { get; }
}
