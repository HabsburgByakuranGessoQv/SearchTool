using Microsoft.Data.Sqlite;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private void UpgradeTypeSortSchema(SqliteTransaction tx) =>
        Execute("CREATE INDEX IF NOT EXISTS ix_check_type ON CheckRecord(JobId,Extension,ItemId,Seq); PRAGMA user_version=24;", tx);

    private void ValidateTypeSortSchema(SqliteTransaction tx)
    {
        var valid = false;
        using (var command = Command("PRAGMA index_list(CheckRecord)", tx))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (reader.GetString(1) == "ix_check_type")
                    valid = reader.GetInt32(2) == 0 && reader.GetString(3) == "c" && reader.GetInt32(4) == 0;
        var columns = new List<(string Name, long Descending, string Collation)>();
        using (var command = Command("PRAGMA index_xinfo(ix_check_type)", tx))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (reader.GetInt64(5) == 1)
                {
                    if (reader.IsDBNull(2) || reader.IsDBNull(4)) throw new InvalidDataException("类型排序索引不完整，任务记录已保留。");
                    columns.Add((reader.GetString(2), reader.GetInt64(3), reader.GetString(4)));
                }
        if (!valid || !columns.SequenceEqual(new[]
            { ("JobId", 0L, "BINARY"), ("Extension", 0L, "BINARY"), ("ItemId", 0L, "BINARY"), ("Seq", 0L, "BINARY") }))
            throw new InvalidDataException("类型排序索引不完整，任务记录已保留。");
    }
}
