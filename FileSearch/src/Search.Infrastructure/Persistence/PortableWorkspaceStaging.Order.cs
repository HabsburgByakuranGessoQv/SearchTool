using Microsoft.Data.Sqlite;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class PortableWorkspaceStaging
{
    private const string OrderedSchema = """
        CREATE TABLE ViewOrder(
            JobId TEXT NOT NULL,Seq INTEGER NOT NULL,ItemId TEXT NOT NULL,
            SortKey ANY NOT NULL,PRIMARY KEY(JobId,Seq),
            FOREIGN KEY(JobId,Seq) REFERENCES Record(JobId,Seq)) STRICT;
        CREATE INDEX view_order ON ViewOrder(JobId,SortKey,ItemId,Seq);
        """;

    private void InsertViewOrder(ResultItem item, string sort, SqliteTransaction transaction) =>
        Execute("INSERT INTO ViewOrder VALUES($job,$seq,$id,$key)", transaction,
            ("$job", item.JobId), ("$seq", item.Sequence), ("$id", item.Id), ("$key", PortableViewOrder.Key(item, sort)));

    // Indexes live only in the bounded private staging database. No source
    // content, native cursor, global sort preference or live task is consulted.
    public PortableOrderedPage ReadOrderedViewPage(PortableOrderedPageRequest request, CancellationToken token = default)
    {
        PortableViewOrder.Validate(request);
        var query = request.Page;
        gate.Wait(token);
        try
        {
            Ready();
            using var interruption = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle!));
            PortableWorkspaceSession session;
            using (var metadata = Command("SELECT Payload FROM Session WHERE JobId=$job", null, ("$job", query.JobId)))
                session = Decode(metadata.ExecuteScalar() as byte[] ?? throw new KeyNotFoundException("保存包中没有此会话。")).Session
                    ?? throw Invalid("会话内容不完整。");
            PortableViewOrder.Validate(request, session.Boundary);
            if (request.Sort != PortableViewOrder.Normalize(session.Query.Sort) || request.Descending != session.Query.Descending)
                throw Invalid("排序与保存时的视图不一致。");
            var direction = request.Descending ? "DESC" : "ASC";
            var comparison = request.Descending ? "<" : ">";
            var eligible = (query.IncludeHistory ? "" : " AND r.Role=0") +
                " AND ($filter IS NULL OR portable_path_contains(r.DisplayPath,$filter))";
            const string join = " FROM ViewOrder o JOIN Record r ON r.JobId=o.JobId AND r.Seq=o.Seq WHERE o.JobId=$job";
            const string tuple = "(o.SortKey,o.ItemId,o.Seq)";
            var after = query.AfterSequence;
            (object Key, string Id, long Sequence)? anchor = after == 0 ? null : ReadAnchor(after);
            if (request.StartAtSequence is { } start)
            {
                var target = ReadAnchor(start);
                var reverse = request.Descending ? "ASC" : "DESC";
                var previous = request.Descending ? ">" : "<";
                using var before = Command("SELECT o.SortKey,o.ItemId,o.Seq" + join + eligible +
                    $" AND {tuple}{previous}($key,$id,$seq) ORDER BY o.SortKey {reverse},o.ItemId {reverse},o.Seq {reverse} LIMIT 1",
                    null, ("$job", query.JobId), ("$filter", query.Filter), ("$key", target.Key),
                    ("$id", target.Id), ("$seq", target.Sequence));
                using var predecessor = before.ExecuteReader();
                anchor = ReadNext(predecessor, token)
                    ? (predecessor.GetValue(0), predecessor.GetString(1), predecessor.GetInt64(2)) : null;
                after = anchor?.Sequence ?? 0;
            }
            var rows = new List<PortableWorkspaceResult>(query.PageSize);
            long bytes = 16 * 1024;
            var more = false;
            using (var command = Command("SELECT r.Payload,length(r.Payload)" + join + eligible +
                (anchor is null ? "" : $" AND {tuple}{comparison}($key,$id,$seq)") +
                $" ORDER BY o.SortKey {direction},o.ItemId {direction},o.Seq {direction} LIMIT $limit",
                null, ("$job", query.JobId), ("$filter", query.Filter), ("$limit", query.PageSize + 1),
                ("$key", anchor?.Key), ("$id", anchor?.Id), ("$seq", anchor?.Sequence)))
            using (var reader = command.ExecuteReader())
            {
                while (ReadNext(reader, token))
                {
                    if (rows.Count == query.PageSize) { more = true; break; }
                    var length = reader.GetInt64(1);
                    if (length <= 0 || length > PortableWorkspaceContract.MaximumRecordBytes) throw Invalid("保存记录超出容量。");
                    if (bytes > PortableViewContract.MaximumPageBytes - length)
                    {
                        if (rows.Count == 0) throw Invalid("保存记录超出分页容量。");
                        more = true; break;
                    }
                    rows.Add(Decode((byte[])reader.GetValue(0)).Result ?? throw Invalid("保存记录缺少结果。"));
                    bytes += length;
                }
            }
            var page = new PortableViewPage(query.ViewId, query.JobId, after, query.IncludeHistory, query.Filter,
                query.IncludeHistory ? session.RecordCount : session.IncludedCount, rows.ToArray(),
                more ? rows[^1].Item.Sequence : null);
            var result = new PortableOrderedPage(request.Sort, request.Descending, request.StartAtSequence, page);
            PortableViewOrder.Validate(result, request, session.Boundary);
            token.ThrowIfCancellationRequested();
            return result;

            (object Key, string Id, long Sequence) ReadAnchor(long sequence)
            {
                token.ThrowIfCancellationRequested();
                using var command = Command("SELECT o.SortKey,o.ItemId,o.Seq" + join + eligible + " AND o.Seq=$seq",
                    null, ("$job", query.JobId), ("$filter", query.Filter), ("$seq", sequence));
                using var reader = command.ExecuteReader();
                if (!ReadNext(reader, token)) throw Invalid("原分页版本不在所选保存范围中，请返回首页。");
                return (reader.GetValue(0), reader.GetString(1), reader.GetInt64(2));
            }
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 9 && token.IsCancellationRequested)
        { throw new OperationCanceledException("会话读取已取消。", error, token); }
        finally { gate.Release(); }
    }
}
