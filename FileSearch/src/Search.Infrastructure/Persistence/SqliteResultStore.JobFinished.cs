using Microsoft.Data.Sqlite;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private static void ValidateJobFinished(JobInfo job)
    {
        if (job.Finished is not null && job.Status is not (JobStatus.Stopped or JobStatus.Completed or JobStatus.CompletedWithIssues or JobStatus.Failed))
            throw new ArgumentException("未结束的任务不能有结束时间。", nameof(job));
    }

    private void UpgradeJobFinishedSchema(SqliteTransaction tx)
    {
        using (var command = Command("SELECT count(*) FROM pragma_table_info('Job') WHERE name='Finished'", tx))
            if (Convert.ToInt64(command.ExecuteScalar()) == 0)
                Execute("ALTER TABLE Job ADD COLUMN Finished TEXT;", tx);
        ValidateJobFinishedSchema(tx);
        Execute("PRAGMA user_version=31;", tx);
    }

    private void ValidateJobFinishedSchema(SqliteTransaction tx)
    {
        using var command = Command("SELECT type,\"notnull\",dflt_value,pk FROM pragma_table_info('Job') WHERE name='Finished'", tx);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != "TEXT" || reader.GetInt64(1) != 0 ||
            !reader.IsDBNull(2) || reader.GetInt64(3) != 0 || reader.Read())
            throw new InvalidDataException("任务结束时间字段无效，原数据已保留。");
    }
}
