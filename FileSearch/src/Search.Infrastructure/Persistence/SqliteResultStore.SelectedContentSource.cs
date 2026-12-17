using System.Text.Json;
using Microsoft.Data.Sqlite;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private void UpgradeSelectedContentSourceSchema(SqliteTransaction tx)
    {
        Execute("ALTER TABLE CheckRecord ADD COLUMN SelectedContentSourceJson TEXT;", tx);
        ValidateSelectedContentSourceSchema(tx);
        Execute("PRAGMA user_version=36;", tx);
    }
    private void ValidateSelectedContentSourceSchema(SqliteTransaction? tx = null)
    {
        using var command = Command("SELECT type,\"notnull\",dflt_value,pk FROM pragma_table_info('CheckRecord') WHERE name='SelectedContentSourceJson'", tx);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != "TEXT" || reader.GetInt64(1) != 0 ||
            !reader.IsDBNull(2) || reader.GetInt64(3) != 0 || reader.Read())
            throw new InvalidDataException("文字来源记录字段无效，原数据已保留。");
    }
    private static SelectedContentSource? ReadSelectedContentSource(SqliteDataReader reader, int index)
    {
        if (reader.IsDBNull(index)) return null;
        var text = reader.GetString(index);
        try
        {
            return SelectedContentSourceCodec.Read(text);
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        { throw new InvalidDataException("文字来源记录无效，原数据已保留。", error); }
    }
}
