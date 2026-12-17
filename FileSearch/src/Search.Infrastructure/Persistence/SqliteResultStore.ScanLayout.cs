using Microsoft.Data.Sqlite;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private void UpgradeScanLayoutSchema(SqliteTransaction tx)
    {
        Execute("ALTER TABLE CheckRecord ADD COLUMN ScanLayoutIdentity TEXT;", tx);
        ValidateScanLayoutSchema(tx);
        Execute("PRAGMA user_version=15;", tx);
    }

    private void ValidateScanLayoutSchema(SqliteTransaction? tx = null)
    {
        using var command = Command("SELECT type,\"notnull\",dflt_value,pk FROM pragma_table_info('CheckRecord') WHERE name='ScanLayoutIdentity'", tx);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != "TEXT" || reader.GetInt64(1) != 0 ||
            !reader.IsDBNull(2) || reader.GetInt64(3) != 0 || reader.Read())
            throw new InvalidDataException("扫描记录字段无效，原数据已保留。");
    }
}
