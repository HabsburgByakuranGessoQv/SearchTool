using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private const int SizeSeekCandidateLimit = 8192;

    private bool HasSmallSizeCandidateSet(string job, ResultFilterRange range, CancellationToken token)
    {
        // Count all versions here so the probe itself reads at most one bounded index range.
        using var command = QueryCommand($"""
            SELECT count(*) FROM (
                SELECT 1 FROM CheckRecord INDEXED BY ix_check_size
                WHERE JobId=$job AND Size BETWEEN $min AND $max
                LIMIT {SizeSeekCandidateLimit + 1}
            )
            """, ("$job", job), ("$min", range.MinimumBytes ?? 0), ("$max", range.MaximumBytes ?? long.MaxValue));
        var count = (long)command.ExecuteScalar()!;
        token.ThrowIfCancellationRequested();
        return count <= SizeSeekCandidateLimit;
    }

    private static string ResultRangeWhere(ResultFilterRange? range, List<(string, object?)> parameters, bool legacyRuleCounts = false,
        bool legacyTemplateCounts = false, bool legacyModernTemplateCounts = false)
    {
        if (range is null) return "";
        var where = "";
        if (range.HasSize)
            where += " AND c.IsDirectory=0" +
                Bound("c.Size", ">=", "$minBytes", range.MinimumBytes ?? 0) + Bound("c.Size", "<=", "$maxBytes", range.MaximumBytes);
        if (range.HasDate)
            where += " AND c.ModifiedTicks>0" +
                Bound("c.ModifiedTicks", ">=", "$modifiedFrom", range.ModifiedFromTicks) +
                Bound("c.ModifiedTicks", "<=", "$modifiedThrough", range.ModifiedThroughTicks);
        if (range.HasCreatedDate)
            where += " AND c.CreatedTicks IS NOT NULL" + Bound("c.CreatedTicks", ">=", "$createdFrom", range.CreatedFromTicks) +
                Bound("c.CreatedTicks", "<=", "$createdThrough", range.CreatedThroughTicks);
        if (range.HasAccessedDate)
            where += " AND c.AccessedTicks IS NOT NULL" + Bound("c.AccessedTicks", ">=", "$accessedFrom", range.AccessedFromTicks) +
                Bound("c.AccessedTicks", "<=", "$accessedThrough", range.AccessedThroughTicks);
        if (range.HasHits)
        {
            parameters.Add(("$nameOnly", RuleSet.NameOnlyProvider));
            parameters.Add(("$fileHash", FileHashContract.Provider));
            parameters.Add(("$changed", ResultItem.ChangedDuringReadReason));
            if (!legacyRuleCounts) parameters.Add(("$changedCleanup", ResultItem.ChangedDuringReadWithCleanupReason));
            parameters.Add(("$excludedCoverage", (int)ReadCoverage.Excluded));
            var spreadsheets = legacyTemplateCounts ? "('.xlsx','.xlsm','.xls','.ods')" :
                legacyModernTemplateCounts ? "('.xlsx','.xlsm','.xls','.xlt','.ods')" :
                "('.xlsx','.xlsm','.xltx','.xltm','.xls','.xlt','.ods')";
            var hits = Bound("c.MatchCount", ">=", "$minHits", range.MinimumHits) +
                Bound("c.MatchCount", "<=", "$maxHits", range.MaximumHits);
            where += " AND c.IsDirectory=0 AND c.Coverage<>$excludedCoverage AND coalesce(c.Provider,'') NOT IN ($nameOnly,$fileHash)" +
                " AND (c.CountComplete=0 OR " + (legacyRuleCounts ? "" : "c.RuleCountsComplete=0 OR c.Reason=$changedCleanup OR ") + "c.Reason=$changed OR " +
                "(c.MatchCount>0 AND c.Provider='document:segments-v1' AND c.Extension IN " + spreadsheets + " " +
                "AND coalesce(substr(c.ScanLayoutIdentity,1,3),'')<>'v2:') OR (1=1" + hits + "))";
        }
        return where;

        string Bound(string column, string comparison, string name, long? value)
        {
            if (value is null) return "";
            parameters.Add((name, value.Value));
            return " AND " + column + comparison + name;
        }
    }
}
