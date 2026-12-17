using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore : IScanComparisonStore
{
    private sealed record ComparisonCursor(ScanComparisonContext Context, string QueryHash, long LastSequence);
    private sealed record ComparisonPosition(string Path, int Kind, long Ordinal, string Name);
    private sealed record ComparisonPair(ComparisonPosition Position, long? EarlierSequence, long? LaterSequence);
    private static readonly JsonSerializerOptions ComparisonJson = new(Protocol.Json)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public ScanComparisonPage QueryComparison(ScanComparisonQuery request, CancellationToken cancellationToken = default)
    {
        request = ScanComparisonQueryContract.Copy(request);
        return QueryRecheckInput(cancellationToken, () =>
        {
            using var transaction = queryConnection.BeginTransaction(deferred: true);
            var cursor = request.Cursor is null ? null : DecodeComparisonCursor(request.Cursor);
            var earlierJob = ReadComparisonJob(request.EarlierJobId, transaction);
            var laterJob = ReadComparisonJob(request.LaterJobId, transaction);
            var earlierBoundary = request.EarlierBoundary ?? cursor?.Context.Earlier.Boundary ?? earlierJob.LastSequence;
            var laterBoundary = request.LaterBoundary ?? cursor?.Context.Later.Boundary ?? laterJob.LastSequence;
            var context = ScanComparisonEvaluator.Capture(earlierJob, earlierBoundary, laterJob, laterBoundary);
            request = request with { EarlierBoundary = earlierBoundary, LaterBoundary = laterBoundary, Cursor = null };
            var queryHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, Protocol.Json)));
            if (cursor is not null && (cursor.Context != context || cursor.QueryHash != queryHash || cursor.LastSequence <= 0))
                throw new ArgumentException("扫描对照游标与当前条件、记录状态或固定边界不一致，请重新开始对照。");
            ComparisonPosition? after = null;
            if (cursor is not null)
            {
                var previous = ReadComparisonItem(cursor.LastSequence, context, transaction);
                after = ComparisonPositionOf(previous);
            }
            var path = after?.Path ?? NextComparisonPath(context, null, transaction);
            var rows = new List<ScanComparisonRow>();
            var examined = 0;
            var lastSequence = cursor?.LastSequence;
            var exhausted = path is null;
            var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(new ScanComparisonPage(context, [], null, 0), Protocol.Json).Length;
            // Reserve for a small sequence-based cursor; long paths are never copied into it.
            const int cursorBudget = 12288;
            while (path is not null && rows.Count < request.PageSize && examined < ScanComparisonQueryContract.MaximumExaminedPairs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pairs = ReadComparisonPairs(context, path, after, transaction);
                if (pairs.Count == 0)
                {
                    path = NextComparisonPath(context, path, transaction);
                    after = null; exhausted = path is null;
                    continue;
                }
                var stoppedForPayload = false;
                foreach (var pair in pairs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var earlier = pair.EarlierSequence is { } left ? ReadComparisonItem(left, context, transaction) : null;
                    var later = pair.LaterSequence is { } right ? ReadComparisonItem(right, context, transaction) : null;
                    if (earlier is not null && ComparisonPositionOf(earlier) != pair.Position ||
                        later is not null && ComparisonPositionOf(later) != pair.Position)
                        throw new InvalidDataException("对照位置与保存的观察不一致，原数据已保留。");
                    var decision = ScanComparisonEvaluator.Evaluate(context, earlier, later);
                    if ((request.Change is null || decision.Change == request.Change) && (!request.ConfirmedOnly || decision.Confirmed))
                    {
                        var row = new ScanComparisonRow(earlier is null ? null : ScanComparisonQueryContract.Observation(earlier),
                            later is null ? null : ScanComparisonQueryContract.Observation(later), decision);
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(row, Protocol.Json).Length + 1;
                        if (payloadBytes + bytes + cursorBudget > PagePayloadBudget)
                        {
                            if (rows.Count == 0) throw new IOException("这一对观察超过对照显示容量，请分别查看两条扫描记录。");
                            stoppedForPayload = true; break;
                        }
                        rows.Add(row); payloadBytes += bytes;
                    }
                    examined++;
                    lastSequence = pair.EarlierSequence ?? pair.LaterSequence;
                    after = pair.Position;
                    if (rows.Count == request.PageSize || examined == ScanComparisonQueryContract.MaximumExaminedPairs) break;
                }
                if (stoppedForPayload) break;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var next = exhausted ? null : lastSequence is { } last
                ? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new ComparisonCursor(context, queryHash, last), Protocol.Json))
                : throw new InvalidDataException("对照读取没有取得可继续的位置。");
            if (next?.Length > ScanComparisonQueryContract.MaximumCursorCharacters)
                throw new InvalidDataException("对照游标超过容量。");
            var page = new ScanComparisonPage(context, rows.ToArray(), next, examined);
            if (JsonSerializer.SerializeToUtf8Bytes(page, Protocol.Json).Length > PagePayloadBudget)
                throw new IOException("对照页面超过传输容量。");
            transaction.Commit();
            return page;
        });
    }

    private JobInfo ReadComparisonJob(string id, SqliteTransaction transaction)
    {
        using var command = ComparisonCommand(transaction, "SELECT * FROM Job WHERE Id=$id", ("$id", id));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadJob(reader) : throw new ArgumentException("选择的扫描记录不存在。");
    }
    private ResultItem ReadComparisonItem(long sequence, ScanComparisonContext context, SqliteTransaction transaction)
    {
        using var command = ComparisonCommand(transaction, $"""
            SELECT {Columns},'[]' FROM CheckRecord c WHERE c.Seq=$seq AND
            ((c.JobId=$earlier AND c.Seq<=$earlierBoundary AND (c.NextSeq IS NULL OR c.NextSeq>$earlierBoundary)) OR
             (c.JobId=$later AND c.Seq<=$laterBoundary AND (c.NextSeq IS NULL OR c.NextSeq>$laterBoundary)))
            """, ComparisonParameters(context).Append(("$seq", (object?)sequence)).ToArray());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadItem(reader) : throw new ArgumentException("对照观察不属于已固定的边界。");
    }
    private string? NextComparisonPath(ScanComparisonContext context, string? after, SqliteTransaction transaction)
    {
        var seek = after is null ? "" : " AND c.Path>$after";
        // Two index seeks followed by a two-value SQLite BINARY comparison. UTF-16
        // ordinal sorting is not SQLite's UTF-8 BINARY ordering for supplementary text.
        using var command = ComparisonCommand(transaction, $"""
            SELECT min(Path) FROM(
                SELECT (SELECT c.Path FROM CheckRecord c INDEXED BY ix_check_path
                    WHERE c.JobId=$earlier AND c.Seq<=$earlierBoundary AND (c.NextSeq IS NULL OR c.NextSeq>$earlierBoundary)
                    {seek} AND NOT {ComparisonRetired} ORDER BY c.Path LIMIT 1) AS Path
                UNION ALL
                SELECT (SELECT c.Path FROM CheckRecord c INDEXED BY ix_check_path
                    WHERE c.JobId=$later AND c.Seq<=$laterBoundary AND (c.NextSeq IS NULL OR c.NextSeq>$laterBoundary)
                    {seek} AND NOT {ComparisonRetired} ORDER BY c.Path LIMIT 1))
            """, ComparisonParameters(context).Append(("$after", (object?)after)).ToArray());
        return command.ExecuteScalar() as string;
    }

    private List<ComparisonPair> ReadComparisonPairs(ScanComparisonContext context, string path,
        ComparisonPosition? after, SqliteTransaction transaction)
    {
        var seek = after is null ? "" : "WHERE (Kind,Ordinal,MemberName)>($kind,$ordinal,$name)";
        using var command = ComparisonCommand(transaction, $"""
            WITH observed AS(
                SELECT c.Seq,c.JobId,c.IsDirectory,c.ArchiveMemberJson,c.MailAttachmentJson
                FROM CheckRecord c INDEXED BY ix_check_path
                WHERE c.JobId=$earlier AND c.Path=$path AND c.Seq<=$earlierBoundary
                    AND (c.NextSeq IS NULL OR c.NextSeq>$earlierBoundary) AND NOT {ComparisonRetired}
                UNION ALL
                SELECT c.Seq,c.JobId,c.IsDirectory,c.ArchiveMemberJson,c.MailAttachmentJson
                FROM CheckRecord c INDEXED BY ix_check_path
                WHERE c.JobId=$later AND c.Path=$path AND c.Seq<=$laterBoundary
                    AND (c.NextSeq IS NULL OR c.NextSeq>$laterBoundary) AND NOT {ComparisonRetired}),
            source AS(
                SELECT c.Seq,c.JobId,
                    CASE WHEN c.ArchiveMemberJson IS NOT NULL AND json_extract(c.ArchiveMemberJson,'$.route')='ExpandedCompoundTar' THEN 4
                         WHEN c.ArchiveMemberJson IS NOT NULL THEN 2 WHEN c.MailAttachmentJson IS NOT NULL THEN 3
                         WHEN c.IsDirectory=1 THEN 1 ELSE 0 END AS Kind,
                    CASE WHEN c.ArchiveMemberJson IS NOT NULL THEN json_extract(c.ArchiveMemberJson,'$.entryIndex')
                         WHEN c.MailAttachmentJson IS NOT NULL THEN json_extract(c.MailAttachmentJson,'$.partIndex')
                         ELSE -1 END AS Ordinal,
                    CASE WHEN c.ArchiveMemberJson IS NOT NULL THEN json_extract(c.ArchiveMemberJson,'$.entryName')
                         WHEN c.MailAttachmentJson IS NOT NULL THEN json_extract(c.MailAttachmentJson,'$.name')
                         ELSE '' END AS MemberName
                FROM observed c)
            SELECT Kind,Ordinal,MemberName,
                min(CASE WHEN JobId=$earlier THEN Seq END), min(CASE WHEN JobId=$later THEN Seq END),
                sum(JobId=$earlier),sum(JobId=$later)
            FROM source {seek} GROUP BY Kind,Ordinal,MemberName
            ORDER BY Kind,Ordinal,MemberName COLLATE BINARY LIMIT 32
            """, ComparisonParameters(context).Concat(new (string, object?)[] {
                ("$path", path), ("$kind", after?.Kind), ("$ordinal", after?.Ordinal), ("$name", after?.Name) }).ToArray());
        var result = new List<ComparisonPair>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2) ||
                reader.GetInt64(5) > 1 || reader.GetInt64(6) > 1)
                throw new InvalidDataException("同一位置存在多个无法可靠配对的观察，请分别查看两条扫描记录；原数据已保留。");
            result.Add(new(new(path, reader.GetInt32(0), reader.GetInt64(1), reader.GetString(2)),
                reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.IsDBNull(4) ? null : reader.GetInt64(4)));
        }
        return result;
    }
    // Retired immutable versions remain in the database but are not current members
    // of either frozen result population. Generic exclusions still appear as unknown.
    private const string ComparisonRetired = """
        (c.Coverage=4 AND coalesce(c.Reason,'') IN('压缩包内容已重新检查，原项目不再属于当前结果。','邮件附件已重新检查，原项目不再属于当前结果。'))
        """;
    private static ComparisonPosition ComparisonPositionOf(ResultItem item)
    {
        _ = ScanComparisonEvaluator.LocationKey(item);
        return item.ArchiveMember is { } archive ? new(item.Path, archive.Route is null ? 2 : 4, archive.EntryIndex, archive.EntryName)
            : item.MailAttachment is { } mail ? new(item.Path, 3, mail.PartIndex, mail.Name)
            : new(item.Path, item.IsDirectory ? 1 : 0, -1, "");
    }
    private static (string, object?)[] ComparisonParameters(ScanComparisonContext context) =>
    [
        ("$earlier", context.Earlier.JobId), ("$earlierBoundary", context.Earlier.Boundary),
        ("$later", context.Later.JobId), ("$laterBoundary", context.Later.Boundary)
    ];
    private SqliteCommand ComparisonCommand(SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = queryConnection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
    private static ComparisonCursor DecodeComparisonCursor(string value)
    {
        try
        {
            var cursor = JsonSerializer.Deserialize<ComparisonCursor>(Convert.FromBase64String(value), ComparisonJson)
                ?? throw new ArgumentException("扫描对照游标为空。");
            if (cursor.Context?.Earlier is null || cursor.Context.Later is null || cursor.QueryHash is not { Length: 64 } ||
                !cursor.QueryHash.All(Uri.IsHexDigit) || cursor.LastSequence <= 0)
                throw new ArgumentException("扫描对照游标无效。");
            return cursor;
        }
        catch (Exception error) when (error is FormatException or JsonException)
        { throw new ArgumentException("扫描对照游标无效。", error); }
    }
}

