using Microsoft.Data.Sqlite;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private void UpgradeJointContentRejectionSchema(SqliteTransaction tx)
    {
        Execute("ALTER TABLE CheckRecord ADD COLUMN JointContentRejectionJson TEXT;", tx);
        ValidateJointContentRejectionSchema(tx);
        Execute("PRAGMA user_version=37;", tx);
    }
    private void ValidateJointContentRejectionSchema(SqliteTransaction? tx = null)
    {
        using var command = Command("SELECT type,\"notnull\",dflt_value,pk FROM pragma_table_info('CheckRecord') WHERE name='JointContentRejectionJson'", tx);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != "TEXT" || reader.GetInt64(1) != 0 ||
            !reader.IsDBNull(2) || reader.GetInt64(3) != 0 || reader.Read())
            throw new InvalidDataException("联合拒绝证明字段无效，原数据已保留。");
    }
    private static JointContentRejection? ReadJointContentRejection(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : JointContentRejectionCodec.Read(reader.GetString(index));

    private static void ValidateJointContentRequests(SqliteConnection source, List<ResultItem> rows, CancellationToken token)
    {
        foreach (var group in rows.Where(item => item.JointContentRejection is not null).GroupBy(item => item.JobId))
        {
            token.ThrowIfCancellationRequested();
            using var command = source.CreateCommand();
            command.CommandText = "SELECT Request FROM Job WHERE Id=$id";
            command.Parameters.AddWithValue("$id", group.Key);
            var json = command.ExecuteScalar() as string ?? throw new InvalidDataException("联合拒绝证明缺少所属任务。");
            try
            {
                var request = System.Text.Json.JsonSerializer.Deserialize<ScanRequest>(json, Protocol.Json)
                    ?? throw new InvalidDataException("联合拒绝证明缺少冻结请求。");
                var validation = new JointContentRejectionProof(request);
                foreach (var item in group) { token.ThrowIfCancellationRequested(); validation.ValidateFor(item.JointContentRejection!, item); }
            }
            catch (Exception error) when (error is ArgumentException or System.Text.Json.JsonException)
            { throw new InvalidDataException("联合拒绝证明与冻结请求不一致，原数据已保留。", error); }
        }
    }
}
