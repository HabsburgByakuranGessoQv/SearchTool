using Microsoft.Data.Sqlite;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore : IIssueGroupsStore
{
    // These categories describe coverage only; arbitrary error text is not interpreted.
    private const string IssueGroupExpression = "CASE c.Coverage WHEN 1 THEN 1 WHEN 2 THEN 2 WHEN 3 THEN 3 ELSE 4 END";

    private static string IssueGroupWhere(IssueGroup group, List<(string, object?)> parameters)
    {
        if (!IssueGroupFilter.IsFailureDetail(group))
        {
            parameters.Add(("$issueGroup", (int)group));
            return IssueGroupExpression + "=$issueGroup";
        }
        if (group == IssueGroup.UnknownReadFailure) return "c.Coverage=2 AND c.ReadFailureKind IS NULL";
        var failure = group switch
        {
            IssueGroup.AccessBlocked => ContentReadFailureKind.AccessBlocked,
            IssueGroup.SourceMissing => ContentReadFailureKind.SourceMissing,
            IssueGroup.UnsupportedFormat => ContentReadFailureKind.UnsupportedFormat,
            _ => throw new ArgumentException("问题原因无效。")
        };
        parameters.Add(("$readFailureKind", (int)failure));
        return "c.Coverage=2 AND c.ReadFailureKind=$readFailureKind";
    }

    public IssueGroupsResult ReadIssueGroups(IssueGroupsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        queryGate.Wait(cancellationToken);
        try
        {
            Ready();
            pathProjectionMayBuild.Reset();
            try
            {
                using var registration = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(queryConnection.Handle!));
                long latest;
                using (var job = QueryCommand("SELECT LastSequence FROM Job WHERE Id=$id", ("$id", request.JobId)))
                using (var jobReader = job.ExecuteReader())
                {
                    if (!jobReader.Read()) throw new KeyNotFoundException("任务不存在。");
                    latest = jobReader.GetInt64(0);
                }
                var boundary = request.Boundary ?? latest;
                if (boundary < 0 || boundary > latest) throw new ArgumentException("结果范围已变化，请重新读取。");
                using var command = QueryCommand($"""
                    SELECT coalesce(sum(({IssueGroupExpression})=1),0), coalesce(sum(({IssueGroupExpression})=2),0),
                           coalesce(sum(({IssueGroupExpression})=3),0), coalesce(sum(({IssueGroupExpression})=4),0),
                           coalesce(sum(c.Coverage=2 AND c.ReadFailureKind=1),0),
                           coalesce(sum(c.Coverage=2 AND c.ReadFailureKind=2),0),
                           coalesce(sum(c.Coverage=2 AND c.ReadFailureKind=3),0),
                           coalesce(sum(c.Coverage=2 AND c.ReadFailureKind IS NULL),0)
                    FROM CheckRecord c INDEXED BY ix_check_path WHERE {ValidAtBoundary} AND {IssueExpression}=1
                    """, ("$job", request.JobId), ("$boundary", boundary));
                using var reader = command.ExecuteReader();
                if (!reader.Read()) throw new InvalidDataException("问题结果统计无法确认，请重新读取。");
                cancellationToken.ThrowIfCancellationRequested();
                var result = new IssueGroupsResult(request.JobId, boundary, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3))
                { ReadFailures = new(reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7)) };
                result.Validate(request);
                return result;
            }
            catch (SqliteException error) when (error.SqliteErrorCode == 9 && cancellationToken.IsCancellationRequested)
            { throw new OperationCanceledException("查询已取消。", error, cancellationToken); }
            finally { pathProjectionMayBuild.Set(); }
        }
        finally { queryGate.Release(); }
    }
}
