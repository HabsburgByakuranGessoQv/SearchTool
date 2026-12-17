using Microsoft.Data.Sqlite;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private void UpgradeReadFailureSchema(SqliteTransaction tx)
    {
        var existing = Convert.ToInt64(Scalar("SELECT count(*) FROM pragma_table_info('CheckRecord') WHERE name='ReadFailureKind'", tx));
        if (existing == 0) Execute("ALTER TABLE CheckRecord ADD COLUMN ReadFailureKind INTEGER;", tx);
        ValidateReadFailureSchema(tx);
        // A downgraded or externally changed schema may carry this field; never adopt unknown values.
        if (existing != 0 && Convert.ToInt64(Scalar("SELECT EXISTS(SELECT 1 FROM CheckRecord WHERE ReadFailureKind IS NOT NULL)", tx)) != 0)
            throw new InvalidDataException("旧版本数据包含无法确认的读取原因，原数据已保留。");
        Execute("PRAGMA user_version=46;", tx);
    }

    private void ValidateReadFailureSchema(SqliteTransaction? tx = null)
    {
        using var command = Command("SELECT type,\"notnull\",dflt_value,pk FROM pragma_table_info('CheckRecord') WHERE name='ReadFailureKind'", tx);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != "INTEGER" || reader.GetInt64(1) != 0 ||
            !reader.IsDBNull(2) || reader.GetInt64(3) != 0 || reader.Read())
            throw new InvalidDataException("读取原因记录字段无效，原数据已保留。");
    }

    private static ContentReadFailureKind? ReadFailureKind(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        var value = reader.GetInt64(ordinal);
        if (value is < 1 or > 3) throw new InvalidDataException("读取原因记录无法识别，原数据已保留。");
        return (ContentReadFailureKind)value;
    }
}
