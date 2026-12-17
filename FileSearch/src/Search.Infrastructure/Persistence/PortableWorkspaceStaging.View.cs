using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class PortableWorkspaceStaging
{
    // This is intentionally separate from the live task query interface. Its
    // original IDs can never be routed to scanning, rechecking or file actions.
    public PortableViewPage ReadViewPage(PortableViewPageRequest request, CancellationToken token = default)
    {
        PortableViewContract.Validate(request);
        gate.Wait(token);
        try
        {
            Ready();
            using var interruption = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle!));
            PortableWorkspaceSession session;
            using (var metadata = Command("SELECT Payload FROM Session WHERE JobId=$job", null, ("$job", request.JobId)))
                session = Decode(metadata.ExecuteScalar() as byte[] ?? throw new KeyNotFoundException("保存包中没有此会话。")).Session
                    ?? throw Invalid("会话内容不完整。");
            if (request.AfterSequence > session.Boundary) throw Invalid("翻页位置超出保存边界。");
            var rows = new List<PortableWorkspaceResult>(request.PageSize);
            long bytes = 16 * 1024;
            var hasMore = false;
            using (var command = Command("SELECT Payload,length(Payload) FROM Record WHERE JobId=$job AND Seq>$after" +
                (request.IncludeHistory ? "" : " AND Role=0") +
                " AND ($filter IS NULL OR portable_path_contains(DisplayPath,$filter)) ORDER BY Seq LIMIT $limit", null,
                ("$job", request.JobId), ("$after", request.AfterSequence),
                ("$filter", string.IsNullOrEmpty(request.Filter) ? null : request.Filter), ("$limit", request.PageSize + 1)))
            using (var reader = command.ExecuteReader())
            {
                while (ReadNext(reader, token))
                {
                    if (rows.Count == request.PageSize) { hasMore = true; break; }
                    var length = reader.GetInt64(1);
                    if (length <= 0 || length > PortableWorkspaceContract.MaximumRecordBytes) throw Invalid("保存记录超出容量。");
                    if (bytes > PortableViewContract.MaximumPageBytes - length)
                    {
                        if (rows.Count == 0) throw Invalid("保存记录超出分页容量。");
                        hasMore = true; break;
                    }
                    rows.Add(Decode((byte[])reader.GetValue(0)).Result ?? throw Invalid("保存记录缺少结果。"));
                    bytes += length;
                }
            }
            var result = new PortableViewPage(request.ViewId, request.JobId, request.AfterSequence, request.IncludeHistory,
                request.Filter, request.IncludeHistory ? session.RecordCount : session.IncludedCount,
                rows.ToArray(), hasMore ? rows[^1].Item.Sequence : null);
            PortableViewContract.Validate(result, request, session.Boundary);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Microsoft.Data.Sqlite.SqliteException error) when (error.SqliteErrorCode == 9 && token.IsCancellationRequested)
        { throw new OperationCanceledException("会话读取已取消。", error, token); }
        finally { gate.Release(); }
    }
}
