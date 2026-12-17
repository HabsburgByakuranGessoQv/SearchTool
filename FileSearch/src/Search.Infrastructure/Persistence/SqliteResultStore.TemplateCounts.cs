using Microsoft.Data.Sqlite;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private const string LegacyTemplateCountScopeSchema =
        "CREATE TABLE LegacyTemplateCountScope(ScopeId TEXT NOT NULL PRIMARY KEY REFERENCES ResultScope(Id) ON DELETE CASCADE) STRICT";

    private void UpgradeTemplateCountSortSchema(SqliteTransaction transaction)
    {
        using (var command = Command("SELECT sql FROM sqlite_schema WHERE type='index' AND name='ix_check_count' AND tbl_name='CheckRecord'", transaction))
            if (command.ExecuteScalar() is not string sql ||
                !MatchesCountIndex(sql, V32CountSortExpression) && !MatchesCountIndex(sql, V35CountSortExpression) && !MatchesCountIndex(sql, CountSortExpression))
                throw new InvalidDataException("模板次数排序索引不完整，原数据已保留。");
        using (var command = Command("SELECT sql FROM sqlite_schema WHERE type='table' AND name='LegacyTemplateCountScope'", transaction))
            if (command.ExecuteScalar() is null) Execute(LegacyTemplateCountScopeSchema + ";", transaction);
        ValidateTemplateCountScopeSchema(transaction);
        // Preserve previously frozen range semantics. Scan facts and stored members are not rewritten.
        Execute("""
            INSERT OR IGNORE INTO LegacyTemplateCountScope(ScopeId) SELECT Id FROM ResultScope;
            DROP INDEX ix_check_count;
            """ + CountSortIndex(V35CountSortExpression) + "; PRAGMA user_version=35;", transaction);
    }

    private void ValidateTemplateCountScopeSchema(SqliteTransaction transaction)
    {
        using var command = Command("SELECT sql FROM sqlite_schema WHERE type='table' AND name='LegacyTemplateCountScope'", transaction);
        if (command.ExecuteScalar() is not string sql || !string.Equals(sql.Trim(), LegacyTemplateCountScopeSchema, StringComparison.Ordinal) ||
            Convert.ToInt64(Scalar("SELECT count(*) FROM sqlite_schema WHERE type='trigger' AND tbl_name='LegacyTemplateCountScope'", transaction)) != 0)
            throw new InvalidDataException("历史模板计数范围的兼容状态无效，原数据已保留。");
    }
}

