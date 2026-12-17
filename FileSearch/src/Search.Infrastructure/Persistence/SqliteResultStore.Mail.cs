using System.Text.Json;
using Microsoft.Data.Sqlite;
using Search.Contracts;
using Search.Application;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private void UpgradeMailAttachmentSchema(SqliteTransaction tx) =>
        Execute("ALTER TABLE CheckRecord ADD COLUMN MailAttachmentJson TEXT;", tx);

    private void ValidateMailAttachmentSchema(SqliteTransaction tx)
    {
        using var command = Command("SELECT type,\"notnull\",dflt_value,pk FROM pragma_table_info('CheckRecord') WHERE name='MailAttachmentJson'", tx);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != "TEXT" || reader.GetInt64(1) != 0 ||
            !reader.IsDBNull(2) || reader.GetInt64(3) != 0 || reader.Read())
            throw new InvalidDataException("邮件附件记录字段无效，原数据已保留。");
    }

    private static MailAttachmentReference? ReadMailAttachment(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        try { return JsonSerializer.Deserialize<MailAttachmentReference>(reader.GetString(ordinal), Protocol.Json)
            ?? throw new InvalidDataException("邮件附件记录为空，原数据已保留。"); }
        catch (JsonException error) { throw new InvalidDataException("邮件附件记录无效，原数据已保留。", error); }
    }
    BatchCommitReceipt IMailRecoveryStore.CompleteMailRecovery(string jobId, MailRecoveryProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        if (string.IsNullOrWhiteSpace(proof.MessagePath) || proof.MessageSha256 is not { Length: 64 } ||
            proof.MessageSha256.Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("邮件恢复依据无效。", nameof(proof));
        lock (gate)
        {
            ReadyWrite();
            var issueId = MailAttachmentContract.InventoryIssueId(proof.MessagePath);
            BatchCommitReceipt? receipt = null;
            var after = "";
            while (true)
            {
                var pending = new List<ResultItem>();
                using (var query = Command($"""
                    SELECT {Columns},c.Locations FROM CheckRecord c INDEXED BY ix_check_path CROSS JOIN CurrentResult v
                    WHERE c.JobId=$job AND c.Path=$path AND c.ItemId>$after COLLATE BINARY
                        AND v.JobId=c.JobId AND v.ItemId=c.ItemId AND v.Seq=c.Seq
                        AND (c.MailAttachmentJson IS NOT NULL OR c.ItemId=$issue)
                        AND c.MatchState=2 AND c.Coverage=3
                        AND c.Reason IN('恢复后尚未复核','邮件附件尚未复核')
                    ORDER BY c.ItemId COLLATE BINARY LIMIT 128
                    """, null, ("$job", jobId), ("$path", proof.MessagePath), ("$issue", issueId), ("$after", after)))
                using (var reader = query.ExecuteReader()) while (reader.Read()) pending.Add(ReadItem(reader));
                if (pending.Count == 0) break;
                var next = pending[^1].Id;
                if (string.CompareOrdinal(next, after) <= 0) throw new InvalidDataException("邮件附件恢复顺序无法确认。");
                LoadRuleResults(connection, pending, CancellationToken.None);
                var retired = pending.Select(item => item with
                {
                    Match = MatchStatus.NotMatched, Coverage = ReadCoverage.Excluded, FailureKind = null, MatchCount = 0,
                    CountComplete = false, Reason = MailAttachmentContract.RetiredReason,
                    Locations = [], ScanLayoutIdentity = null, MetadataMatches = null, FileHashes = null,
                    Provider = item.Provider == FileHashContract.Provider ? null : item.Provider,
                    RuleResults = item.RuleResults.Select(rule => rule with
                    { Match = MatchStatus.NotMatched, MatchCount = 0, CountComplete = false }).ToArray()
                }).ToArray();
                receipt = CommitWithFacts(jobId, retired);
                after = next;
            }
            var job = receipt?.Job ?? GetJobCore(jobId, null) ?? throw new IOException("邮件恢复后的任务无法读取。");
            return receipt ?? new(job.LastSequence, job);
        }
    }

}
