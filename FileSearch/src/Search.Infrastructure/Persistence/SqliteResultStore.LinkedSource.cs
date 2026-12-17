using System.Text.Json;
using Microsoft.Data.Sqlite;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private void UpgradeLinkedSourceSchema(SqliteTransaction tx)
    {
        Execute("ALTER TABLE CheckRecord ADD COLUMN LinkedSourceJson TEXT;", tx);
        ValidateLinkedSourceSchema(tx);
        Execute("PRAGMA user_version=44;", tx);
    }

    private void ValidateLinkedSourceSchema(SqliteTransaction? tx = null)
    {
        using var command = Command("SELECT type,\"notnull\",dflt_value,pk FROM pragma_table_info('CheckRecord') WHERE name='LinkedSourceJson'", tx);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != "TEXT" || reader.GetInt64(1) != 0 ||
            !reader.IsDBNull(2) || reader.GetInt64(3) != 0 || reader.Read())
            throw new InvalidDataException("链接来源记录字段无效，原数据已保留。");
    }

    private static LinkedFileSource? ReadLinkedSource(SqliteDataReader reader, int index)
    {
        if (reader.IsDBNull(index)) return null;
        try { return LinkedFileSourceCodec.Read(reader.GetString(index)); }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidDataException)
        { throw new InvalidDataException("链接文件来源记录无效，原数据已保留。", error); }
    }
}
