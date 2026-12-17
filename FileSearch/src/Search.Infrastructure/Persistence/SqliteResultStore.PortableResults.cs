using System.Globalization;
using System.Text.Json;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

// Uses the established read gate and immutable sequence identities. No schema,
// writer, live result, source file or shared query behavior is changed here.
public sealed partial class SqliteResultStore : IPortableResultSource
{
    public JobInfo ReadPortableJob(string jobId, long boundary, CancellationToken cancellationToken = default)
    {
        ValidateId(jobId);
        if (boundary < 0 || jobId.Contains('\0') || !PreviewLayoutContract.WellFormed(jobId))
            throw new ArgumentException("会话来源边界无效。");
        return QueryRecheckInput(cancellationToken, () =>
        {
            JobInfo job;
            using (var query = QueryCommand("SELECT * FROM Job WHERE Id=$job", ("$job", jobId)))
            using (var reader = query.ExecuteReader())
                job = reader.Read() ? ReadJob(reader) : throw PortableSourceUnavailable();
            if (boundary > job.LastSequence) throw PortableSourceUnavailable();
            var counts = GetBoundaryCounts(jobId, boundary, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // Status and timestamps describe the source task at capture time;
            // result counters and LastSequence describe the chosen boundary.
            return job with { LastSequence = boundary, Processed = counts.Processed,
                Matches = counts.Found, Undetermined = counts.Unknown, Issues = counts.Issues };
        });
    }

    public PortableResultSourcePage ReadPortableVersions(string jobId, long boundary,
        IReadOnlyList<ResultMemberReference> selected, bool includeHistory, long afterSequence = 0,
        int pageSize = PortableResultSourceContract.PageSize, CancellationToken cancellationToken = default)
    {
        var anchors = PortableResultSourceContract.CopySelection(jobId, boundary, selected, afterSequence, pageSize);
        return QueryRecheckInput(cancellationToken, () =>
        {
            using var snapshot = queryConnection.BeginTransaction(deferred: true);
            var parameters = new List<(string, object?)> { ("$job", jobId), ("$after", afterSequence) };
            var values = new string[anchors.Length];
            for (var index = 0; index < anchors.Length; index++)
            {
                values[index] = "($item" + index + ",$seq" + index + ")";
                parameters.Add(("$item" + index, anchors[index].ItemId));
                parameters.Add(("$seq" + index, anchors[index].Sequence));
            }
            var selection = "selected(ItemId,Seq) AS (VALUES " + string.Join(',', values) + ")";
            // Each requested revision must still exist. A partial selection
            // must never become a seemingly successful smaller export.
            using (var present = QueryCommand("WITH " + selection +
                " SELECT count(*) FROM selected s JOIN CheckRecord c ON c.JobId=$job AND c.ItemId=s.ItemId AND c.Seq=s.Seq",
                parameters.Where(value => value.Item1 != "$after").ToArray()))
                if (Convert.ToInt64(present.ExecuteScalar(), CultureInfo.InvariantCulture) != anchors.Length)
                    throw PortableSourceUnavailable();
            string sql;
            if (includeHistory)
            {
                sql = "WITH " + selection + $" SELECT {Columns},c.Locations,s.Seq FROM selected s " +
                    "JOIN CheckRecord c INDEXED BY ix_check_item ON c.JobId=$job AND c.ItemId=s.ItemId AND c.Seq<=s.Seq " +
                    "WHERE c.Seq>$after ORDER BY c.Seq";
            }
            else
            {
                // Only recursively needed deferred originals accompany the
                // snapshots when optional history is off. A decreasing sequence
                // prevents malformed cycles; later validation checks each link.
                sql = "WITH RECURSIVE " + selection + ", needed(Seq) AS (" +
                    "SELECT Seq FROM selected UNION SELECT c.RecheckedFromSeq FROM CheckRecord c " +
                    "JOIN needed n ON c.Seq=n.Seq JOIN selected s ON s.ItemId=c.ItemId " +
                    "WHERE c.JobId=$job AND c.RecheckedFromSeq IS NOT NULL AND c.RecheckedFromSeq<c.Seq LIMIT " +
                    (PortableWorkspaceContract.MaximumRecords + 1).ToString(CultureInfo.InvariantCulture) + ") " +
                    $"SELECT {Columns},c.Locations,s.Seq FROM needed n JOIN CheckRecord c ON c.Seq=n.Seq " +
                    "JOIN selected s ON c.ItemId=s.ItemId WHERE c.JobId=$job AND c.Seq<=$afterBoundary AND c.Seq>$after ORDER BY c.Seq";
                parameters.Add(("$afterBoundary", boundary));
            }
            sql += " LIMIT " + (pageSize + 1).ToString(CultureInfo.InvariantCulture);
            var rows = new List<ResultItem>(pageSize);
            var roles = new List<PortableResultRole>(pageSize);
            var hasMore = false;
            long payloadBytes = 0;
            using (var query = QueryCommand(sql, parameters.ToArray()))
            using (var reader = query.ExecuteReader())
            {
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (rows.Count == pageSize) { hasMore = true; break; }
                    var item = ReadItem(reader);
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json).LongLength;
                    if (bytes > PortableWorkspaceContract.MaximumRecordBytes) throw PortableSourceUnavailable();
                    if (rows.Count != 0 && bytes > PortableResultSourceContract.MaximumPageBytes - payloadBytes)
                    { hasMore = true; break; }
                    payloadBytes += bytes;
                    rows.Add(item);
                    roles.Add(item.Sequence == reader.GetInt64(30) ? PortableResultRole.Snapshot :
                        includeHistory ? PortableResultRole.History : PortableResultRole.Dependency);
                }
            }
            if (rows.Count != 0)
            {
                var ruleParameters = rows.Select((item, index) => ("$portable" + index, (object?)item.Sequence)).ToArray();
                var names = string.Join(',', ruleParameters.Select(value => value.Item1));
                using var ruleBounds = QueryCommand("SELECT 1 FROM RuleCheck WHERE Seq IN(" + names +
                    ") GROUP BY Seq HAVING count(*)>64 OR max(length(RuleId))>256 LIMIT 1", ruleParameters);
                if (ruleBounds.ExecuteScalar() is not null) throw PortableSourceUnavailable();
            }
            LoadRuleResults(queryConnection, rows, cancellationToken);
            long fullBytes = 0; var keep = 0;
            foreach (var item in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json).LongLength;
                if (length > Protocol.MaxFrameBytes) throw PortableSourceUnavailable();
                if (keep != 0 && length > PortableResultSourceContract.MaximumPageBytes - fullBytes) break;
                fullBytes += length; keep++;
            }
            if (keep != rows.Count) { rows.RemoveRange(keep, rows.Count - keep); hasMore = true; }
            cancellationToken.ThrowIfCancellationRequested();
            snapshot.Commit();
            var result = rows.Select((item, index) => new PortableWorkspaceResult(roles[index], item)).ToArray();
            return new PortableResultSourcePage(result, hasMore ? rows[^1].Sequence : null);
        });
    }

    private static InvalidDataException PortableSourceUnavailable() =>
        new("会话来源记录已不可确认，请重新选择；原记录保持不变。");
}
