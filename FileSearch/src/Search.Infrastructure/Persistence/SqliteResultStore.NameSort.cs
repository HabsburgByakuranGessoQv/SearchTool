using Microsoft.Data.Sqlite;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private void UpgradeNameSortSchema(SqliteTransaction tx)
    {
        Execute("ALTER TABLE CheckRecord ADD COLUMN NameSort TEXT NOT NULL DEFAULT '';", tx);
        long? after = null;
        using var update = Command("UPDATE CheckRecord SET NameSort=$name WHERE Seq=$seq", tx);
        var name = update.Parameters.Add("$name", SqliteType.Text);
        var sequence = update.Parameters.Add("$seq", SqliteType.Integer);
        while (true)
        {
            var batch = new List<(long Sequence, string Name)>();
            using (var command = after is null
                ? Command("SELECT Seq,Path,IsDirectory FROM CheckRecord ORDER BY Seq LIMIT 256", tx)
                : Command("SELECT Seq,Path,IsDirectory FROM CheckRecord WHERE Seq>$after ORDER BY Seq LIMIT 256", tx, ("$after", after.Value)))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    batch.Add((reader.GetInt64(0), new ResultItem { Path = reader.GetString(1), IsDirectory = ReadIsDirectory(reader.GetInt64(2)) }.Name));
            if (batch.Count == 0) break;
            foreach (var item in batch)
            {
                name.Value = item.Name; sequence.Value = item.Sequence;
                if (update.ExecuteNonQuery() != 1) throw new InvalidDataException("名称排序数据未能完整保存。原记录已保留。");
            }
            after = batch[^1].Sequence;
        }
        Execute("CREATE INDEX ix_check_name ON CheckRecord(JobId,NameSort,ItemId,Seq); PRAGMA user_version=18;", tx);
    }

    private void ValidateNameSortSchema(SqliteTransaction tx)
    {
        var columnValid = false;
        using (var command = Command("PRAGMA table_info(CheckRecord)", tx))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (reader.GetString(1) == "NameSort")
                    columnValid = reader.GetString(2).Equals("TEXT", StringComparison.OrdinalIgnoreCase) && reader.GetInt32(3) == 1;
        var indexValid = false;
        using (var command = Command("PRAGMA index_list(CheckRecord)", tx))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (reader.GetString(1) == "ix_check_name")
                    indexValid = reader.GetInt32(2) == 0 && reader.GetString(3) == "c" && reader.GetInt32(4) == 0;
        var columns = new List<(string Name, long Descending, string Collation)>();
        using (var command = Command("PRAGMA index_xinfo(ix_check_name)", tx))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (reader.GetInt64(5) == 1)
                {
                    if (reader.IsDBNull(2) || reader.IsDBNull(4)) throw new InvalidDataException("名称排序索引不完整，任务记录已保留。");
                    columns.Add((reader.GetString(2), reader.GetInt64(3), reader.GetString(4)));
                }
        if (!columnValid || !indexValid || !columns.SequenceEqual(new[]
            { ("JobId", 0L, "BINARY"), ("NameSort", 0L, "BINARY"), ("ItemId", 0L, "BINARY"), ("Seq", 0L, "BINARY") }))
            throw new InvalidDataException("名称排序索引不完整，任务记录已保留。");
    }
}
