using Microsoft.Data.Sqlite;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private static string DateSortIndex(string name, string column) =>
        $"CREATE INDEX {name} ON CheckRecord(JobId,coalesce({column},-1),ItemId,Seq)";

    private void UpgradeResultDateSortSchema(SqliteTransaction tx)
    {
        foreach (var (name, column) in new[] { ("ix_check_created", "CreatedTicks"), ("ix_check_accessed", "AccessedTicks") })
        {
            using var command = Command("SELECT sql FROM sqlite_schema WHERE type='index' AND name=$name", tx, ("$name", name));
            var existing = command.ExecuteScalar() as string;
            if (existing is not null && !string.Equals(existing.Trim(), DateSortIndex(name, column), StringComparison.Ordinal))
                throw new InvalidDataException("日期排序索引无效，原数据已保留。");
            if (existing is null) Execute(DateSortIndex(name, column) + ";", tx);
        }
    }

    private void ValidateResultDateSortSchema(SqliteTransaction tx)
    {
        foreach (var (name, column) in new[] { ("ix_check_created", "CreatedTicks"), ("ix_check_accessed", "AccessedTicks") })
        {
            using var command = Command("SELECT sql FROM sqlite_schema WHERE type='index' AND name=$name AND tbl_name='CheckRecord'", tx, ("$name", name));
            if (command.ExecuteScalar() is not string sql || !string.Equals(sql.Trim(), DateSortIndex(name, column), StringComparison.Ordinal))
                throw new InvalidDataException("日期排序索引无效，原数据已保留。");
        }
    }

    private void UpgradeResultDatesSchema(SqliteTransaction tx) => Execute(
        "ALTER TABLE CheckRecord ADD COLUMN CreatedTicks INTEGER; ALTER TABLE CheckRecord ADD COLUMN AccessedTicks INTEGER;", tx);

    private void ValidateResultDatesSchema(SqliteTransaction tx)
    {
        foreach (var name in new[] { "CreatedTicks", "AccessedTicks" })
        {
            using var command = Command("SELECT type,\"notnull\",dflt_value,pk FROM pragma_table_info('CheckRecord') WHERE name=$name", tx, ("$name", name));
            using var reader = command.ExecuteReader();
            if (!reader.Read() || reader.GetString(0) != "INTEGER" || reader.GetInt64(1) != 0 ||
                !reader.IsDBNull(2) || reader.GetInt64(3) != 0 || reader.Read())
                throw new InvalidDataException("结果日期字段无效，原数据已保留。");
        }
    }

    private static DateTimeOffset? ReadResultDate(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        var ticks = reader.GetInt64(ordinal);
        if (ticks < 0 || ticks > DateTimeOffset.MaxValue.UtcTicks)
            throw new InvalidDataException("结果日期无效，原数据已保留。");
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }
}
