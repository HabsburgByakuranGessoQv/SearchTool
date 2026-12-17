using Microsoft.Data.Sqlite;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private const string LegacyModernTemplateCountScopeSchema =
        "CREATE TABLE LegacyModernTemplateCountScope(ScopeId TEXT NOT NULL PRIMARY KEY REFERENCES ResultScope(Id) ON DELETE CASCADE) STRICT";

    private void UpgradeModernTemplateCountSortSchema(SqliteTransaction transaction)
    {
        using (var command = Command("SELECT sql FROM sqlite_schema WHERE type='index' AND name='ix_check_count' AND tbl_name='CheckRecord'", transaction))
            if (command.ExecuteScalar() is not string sql ||
                !MatchesCountIndex(sql, V35CountSortExpression) && !MatchesCountIndex(sql, CountSortExpression))
                throw new InvalidDataException("模板次数排序索引不完整，原数据已保留。");
        using (var command = Command("SELECT sql FROM sqlite_schema WHERE type='table' AND name='LegacyModernTemplateCountScope'", transaction))
            if (command.ExecuteScalar() is null) Execute(LegacyModernTemplateCountScopeSchema + ";", transaction);
        ValidateModernTemplateCountScopeSchema(transaction);
        // Previously frozen ranges keep their original count interpretation.
        Execute("""
            INSERT OR IGNORE INTO LegacyModernTemplateCountScope(ScopeId) SELECT Id FROM ResultScope;
            DROP INDEX ix_check_count;
            """ + CountSortIndex(CountSortExpression) + "; PRAGMA user_version=47;", transaction);
    }

    private void ValidateModernTemplateCountScopeSchema(SqliteTransaction transaction)
    {
        using var command = Command("SELECT sql FROM sqlite_schema WHERE type='table' AND name='LegacyModernTemplateCountScope'", transaction);
        if (command.ExecuteScalar() is not string sql || !string.Equals(sql.Trim(), LegacyModernTemplateCountScopeSchema, StringComparison.Ordinal) ||
            Convert.ToInt64(Scalar("SELECT count(*) FROM sqlite_schema WHERE type='trigger' AND tbl_name='LegacyModernTemplateCountScope'", transaction)) != 0)
            throw new InvalidDataException("历史模板计数范围的兼容状态无效，原数据已保留。");
    }
}
