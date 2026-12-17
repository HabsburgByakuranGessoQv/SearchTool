using Microsoft.Data.Sqlite;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private const string V26CountSortExpression = "CASE WHEN CountComplete=1 AND IsDirectory=0 AND Coverage<>4 AND coalesce(Provider,'') NOT IN ('" +
        RuleSet.NameOnlyProvider + "','" + FileHashContract.Provider + "') AND coalesce(Reason,'')<>'" +
        ResultItem.ChangedDuringReadReason + "' THEN MatchCount ELSE -1 END";
    private const string V30CountSortExpression = "CASE WHEN CountComplete=1 AND IsDirectory=0 AND Coverage<>4 AND coalesce(Provider,'') NOT IN ('" +
        RuleSet.NameOnlyProvider + "','" + FileHashContract.Provider + "') AND coalesce(Reason,'')<>'" +
        ResultItem.ChangedDuringReadReason + "' AND NOT (MatchCount>0 AND coalesce(Provider,'')='document:segments-v1' AND Extension IN ('.xlsx','.xlsm','.xls','.ods') " +
        "AND coalesce(substr(ScanLayoutIdentity,1,3),'')<>'v2:') THEN MatchCount ELSE -1 END";
    private static readonly string V32CountSortExpression = V30CountSortExpression.Replace("WHEN CountComplete=1",
        "WHEN RuleCountsComplete=1 AND CountComplete=1", StringComparison.Ordinal)
        .Replace("coalesce(Reason,'')<>'" + ResultItem.ChangedDuringReadReason + "'",
            "coalesce(Reason,'') NOT IN ('" + ResultItem.ChangedDuringReadReason + "','" +
                ResultItem.ChangedDuringReadWithCleanupReason + "')", StringComparison.Ordinal);
    private static readonly string V35CountSortExpression = V32CountSortExpression.Replace(
        "('.xlsx','.xlsm','.xls','.ods')", "('.xlsx','.xlsm','.xls','.xlt','.ods')", StringComparison.Ordinal);
    private static readonly string CountSortExpression = V35CountSortExpression.Replace(
        "('.xlsx','.xlsm','.xls','.xlt','.ods')", "('.xlsx','.xlsm','.xltx','.xltm','.xls','.xlt','.ods')", StringComparison.Ordinal);
    private const string PreviousCountSortExpression = "CASE WHEN CountComplete=1 THEN MatchCount ELSE -1 END";
    private const string LegacyCountScopeSchema = "CREATE TABLE LegacyCountScope(ScopeId TEXT NOT NULL PRIMARY KEY REFERENCES ResultScope(Id) ON DELETE CASCADE) STRICT";
    private static string CountSortIndex(string expression) => $"CREATE INDEX ix_check_count ON CheckRecord(JobId,{expression},ItemId,Seq)";
    private static bool MatchesCountIndex(string sql, string expression)
    {
        var expected = CountSortIndex(expression);
        return string.Equals(sql.Trim(), expected, StringComparison.Ordinal) ||
            string.Equals(sql.Trim(), expected.Replace("CREATE INDEX ", "CREATE INDEX IF NOT EXISTS ", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    private void UpgradeCountSortSchema(SqliteTransaction tx)
    {
        using var command = Command("SELECT sql FROM sqlite_schema WHERE type='index' AND name='ix_check_count' AND tbl_name='CheckRecord'", tx);
        var current = command.ExecuteScalar() as string;
        if (current is not null && !MatchesCountIndex(current, PreviousCountSortExpression) &&
            !MatchesCountIndex(current, V26CountSortExpression) && !MatchesCountIndex(current, V30CountSortExpression) &&
            !MatchesCountIndex(current, V32CountSortExpression) && !MatchesCountIndex(current, V35CountSortExpression) && !MatchesCountIndex(current, CountSortExpression))
            throw new InvalidDataException("命中排序索引不完整，任务记录已保留。");
        if (current is not null) Execute("DROP INDEX ix_check_count;", tx);
        Execute(CountSortIndex(V26CountSortExpression) + "; PRAGMA user_version=26;", tx);
    }

    private void UpgradeUncertainCountSortSchema(SqliteTransaction tx)
    {
        using var command = Command("SELECT sql FROM sqlite_schema WHERE type='index' AND name='ix_check_count' AND tbl_name='CheckRecord'", tx);
        var sql = command.ExecuteScalar() as string;
        if (sql is not null && (MatchesCountIndex(sql, V30CountSortExpression) || MatchesCountIndex(sql, V32CountSortExpression) || MatchesCountIndex(sql, V35CountSortExpression) || MatchesCountIndex(sql, CountSortExpression)))
        {
            Execute("PRAGMA user_version=30;", tx);
            return;
        }
        if (sql is null || !MatchesCountIndex(sql, V26CountSortExpression))
            throw new InvalidDataException("命中排序索引不完整，任务记录已保留。");
        Execute("DROP INDEX ix_check_count; " + CountSortIndex(V30CountSortExpression) + "; PRAGMA user_version=30;", tx);
    }

    private void UpgradeRuleCountSortSchema(SqliteTransaction tx)
    {
        using (var command = Command("SELECT sql FROM sqlite_schema WHERE type='index' AND name='ix_check_count' AND tbl_name='CheckRecord'", tx))
            if (command.ExecuteScalar() is not string sql ||
                !MatchesCountIndex(sql, V30CountSortExpression) && !MatchesCountIndex(sql, V32CountSortExpression) && !MatchesCountIndex(sql, V35CountSortExpression) && !MatchesCountIndex(sql, CountSortExpression))
                throw new InvalidDataException("命中排序索引不完整，任务记录已保留。");
        using (var command = Command("SELECT count(*) FROM pragma_table_info('CheckRecord') WHERE name='RuleCountsComplete'", tx))
            if (Convert.ToInt64(command.ExecuteScalar()) == 0)
                Execute("ALTER TABLE CheckRecord ADD COLUMN RuleCountsComplete INTEGER NOT NULL DEFAULT 1;", tx);
        ValidateRuleCountSortSchema(tx);
        using (var command = Command("SELECT sql FROM sqlite_schema WHERE type='table' AND name='LegacyCountScope'", tx))
            if (command.ExecuteScalar() is null) Execute(LegacyCountScopeSchema + ";", tx);
        ValidateLegacyCountScopeSchema(tx);
        // This is a derived query key, not a rewrite of historical scan facts.
        // Populate it and replace the index in the same backed-up migration.
        Execute("""
            UPDATE CheckRecord SET RuleCountsComplete = CASE WHEN EXISTS
                (SELECT 1 FROM RuleCheck r WHERE r.Seq=CheckRecord.Seq AND r.CountComplete=0) THEN 0 ELSE 1 END
            WHERE RuleCountsComplete <> CASE WHEN EXISTS
                (SELECT 1 FROM RuleCheck r WHERE r.Seq=CheckRecord.Seq AND r.CountComplete=0) THEN 0 ELSE 1 END;
            INSERT OR IGNORE INTO LegacyCountScope(ScopeId) SELECT Id FROM ResultScope;
            DROP INDEX ix_check_count;
            """ + CountSortIndex(V32CountSortExpression) + "; PRAGMA user_version=32;", tx);
    }

    private void ValidateLegacyCountScopeSchema(SqliteTransaction tx)
    {
        using var command = Command("SELECT sql FROM sqlite_schema WHERE type='table' AND name='LegacyCountScope'", tx);
        if (command.ExecuteScalar() is not string sql || !string.Equals(sql.Trim(), LegacyCountScopeSchema, StringComparison.Ordinal) ||
            Convert.ToInt64(Scalar("SELECT count(*) FROM sqlite_schema WHERE type='trigger' AND tbl_name='LegacyCountScope'", tx)) != 0)
            throw new InvalidDataException("历史结果范围的计数方式无效，原数据已保留。");
    }

    private void ValidateRuleCountSortSchema(SqliteTransaction tx)
    {
        using var command = Command("SELECT type,\"notnull\",dflt_value,pk FROM pragma_table_info('CheckRecord') WHERE name='RuleCountsComplete'", tx);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != "INTEGER" || reader.GetInt64(1) != 1 ||
            reader.IsDBNull(2) || reader.GetString(2) != "1" || reader.GetInt64(3) != 0 || reader.Read())
            throw new InvalidDataException("规则次数排序状态无效，原数据已保留。");
    }

    private void ValidateCountSortSchema(SqliteTransaction tx)
    {
        using var command = Command("SELECT sql FROM sqlite_schema WHERE type='index' AND name='ix_check_count' AND tbl_name='CheckRecord'", tx);
        var sql = command.ExecuteScalar() as string;
        if (sql is null || !MatchesCountIndex(sql, CountSortExpression))
            throw new InvalidDataException("命中排序索引不完整，任务记录已保留。");
    }

    private static long CountSortKey(ResultItem item) => item.CountComplete && item.RuleResults.All(rule => rule.CountComplete) &&
        !item.IsDirectory && item.Coverage != ReadCoverage.Excluded &&
        item.Provider != RuleSet.NameOnlyProvider && item.Provider != FileHashContract.Provider && !item.ChangedDuringRead &&
        !(item.MatchCount > 0 && item.Provider == "document:segments-v1" && item.Extension is (".xlsx" or ".xlsm" or ".xltx" or ".xltm" or ".xls" or ".xlt" or ".ods") &&
          item.ScanLayoutIdentity?.StartsWith("v2:", StringComparison.Ordinal) != true) ? item.MatchCount : -1;
}
