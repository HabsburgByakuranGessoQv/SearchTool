using Search.Contracts;

namespace Search.CoreHost;

internal static class McpCountProjection
{
    internal static (long Count, bool Complete) ProjectOverall(ResultItem item)
    {
        if (item.CountComplete && (item.RuleResults is null || item.RuleResults.Any(rule => rule is null || !rule.CountComplete)))
            return (0, false);
        return Project(item, item.MatchCount, item.CountComplete);
    }

    internal static (long Count, bool Complete) Project(ResultItem item, long count, bool complete)
    {
        if (item.ChangedDuringRead) return (0, false);
        if (count > 0 && item.Provider == "document:segments-v1" &&
            item.Extension is (".xlsx" or ".xlsm" or ".xltx" or ".xltm" or ".xls" or ".xlt" or ".ods") &&
            item.ScanLayoutIdentity?.StartsWith("v2:", StringComparison.Ordinal) != true)
            return (1, false);
        return (count, complete);
    }
}
