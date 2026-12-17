using System.Text.Json;
using Microsoft.Data.Sqlite;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private static readonly string ArchiveRecoveryQuery = $"""
        SELECT {Columns},c.Locations FROM CheckRecord c INDEXED BY ix_check_path CROSS JOIN CurrentResult v
        WHERE c.JobId=$job AND c.Path=$path AND c.ItemId>$after COLLATE BINARY
            AND v.JobId=c.JobId AND v.ItemId=c.ItemId AND v.Seq=c.Seq
            AND ((c.ArchiveMemberJson IS NULL AND c.ItemId=$issue)
                OR (c.ArchiveMemberJson IS NOT NULL AND json_extract(c.ArchiveMemberJson,'$.route') IS $route))
            AND c.MatchState=2 AND c.Coverage=3
            AND c.Reason IN('恢复后尚未复核','压缩包内文件尚未复核')
        ORDER BY c.ItemId COLLATE BINARY LIMIT 128
        """;

    BatchCommitReceipt IArchiveRecoveryStore.CompleteArchiveRecovery(string jobId, ArchiveRecoveryProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        if (string.IsNullOrWhiteSpace(proof.ContainerPath) || proof.ContainerSha256 is not { Length: 64 } ||
            proof.ContainerSha256.Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("压缩包恢复依据无效。", nameof(proof));
        lock (gate)
        {
            ReadyWrite();
            var issueId = ArchiveMemberContract.ContainerIssueId(proof.ContainerPath, proof.Route);
            BatchCommitReceipt? receipt = null;
            var after = "";
            while (true)
            {
                var pending = new List<ResultItem>();
                using (var query = Command(ArchiveRecoveryQuery, null, ("$job", jobId), ("$path", proof.ContainerPath),
                    ("$issue", issueId), ("$after", after), ("$route", proof.Route?.ToString())))
                using (var reader = query.ExecuteReader())
                    while (reader.Read()) pending.Add(ReadItem(reader));
                if (pending.Count == 0) break;
                var next = pending[^1].Id;
                if (string.CompareOrdinal(next, after) <= 0) throw new InvalidDataException("压缩包恢复顺序无法确认。");
                LoadRuleResults(connection, pending, CancellationToken.None);
                var excluded = pending.Select(item => item with
                {
                    Match = MatchStatus.NotMatched, Coverage = ReadCoverage.Excluded, FailureKind = null, MatchCount = 0,
                    CountComplete = false, Reason = ArchiveMemberContract.RetiredReason,
                    Locations = [], ScanLayoutIdentity = null, MetadataMatches = null, FileHashes = null,
                    Provider = item.Provider == FileHashContract.Provider ? null : item.Provider,
                    RuleResults = item.RuleResults.Select(rule => rule with
                    { Match = MatchStatus.NotMatched, MatchCount = 0, CountComplete = false }).ToArray()
                }).ToArray();
                receipt = CommitWithFacts(jobId, excluded);
                after = next;
            }
            var job = receipt?.Job ?? GetJobCore(jobId, null) ?? throw new IOException("压缩包恢复后的任务无法读取。");
            return receipt ?? new(job.LastSequence, job);
        }
    }

    private void UpgradeArchiveMemberSchema(SqliteTransaction tx)
    {
        Execute("ALTER TABLE CheckRecord ADD COLUMN ArchiveMemberJson TEXT;", tx);
        ValidateArchiveMemberSchema(tx);
        Execute("PRAGMA user_version=21;", tx);
    }

    // Schema 21 existed only as a candidate; retain its immutable facts while rebuilding derived search fields.
    private void UpgradeArchiveLabels(SqliteTransaction tx)
    {
        long after = 0;
        using var update = Command("UPDATE CheckRecord SET NameSort=$name,Extension=$extension,PathSearch=$search WHERE Seq=$seq", tx);
        var name = update.Parameters.Add("$name", SqliteType.Text);
        var extension = update.Parameters.Add("$extension", SqliteType.Text);
        var search = update.Parameters.Add("$search", SqliteType.Text);
        var sequence = update.Parameters.Add("$seq", SqliteType.Integer);
        while (true)
        {
            var batch = new List<ResultItem>();
            using (var command = Command($"SELECT {Columns},c.Locations FROM CheckRecord c WHERE c.ArchiveMemberJson IS NOT NULL AND c.Seq>$after ORDER BY c.Seq LIMIT 256", tx, ("$after", after)))
            using (var reader = command.ExecuteReader())
                while (reader.Read()) batch.Add(ReadItem(reader));
            if (batch.Count == 0) break;
            foreach (var item in batch)
            {
                name.Value = item.Name; extension.Value = item.Extension;
                search.Value = item.DisplayPath.ToUpperInvariant(); sequence.Value = item.Sequence;
                if (update.ExecuteNonQuery() != 1) throw new InvalidDataException("压缩包成员检索信息未能完整更新，原记录已保留。");
            }
            after = batch[^1].Sequence;
        }
    }

    private void ValidateArchiveMemberSchema(SqliteTransaction tx)
    {
        using var command = Command("SELECT type,\"notnull\",dflt_value,pk FROM pragma_table_info('CheckRecord') WHERE name='ArchiveMemberJson'", tx);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != "TEXT" || reader.GetInt64(1) != 0 ||
            !reader.IsDBNull(2) || reader.GetInt64(3) != 0 || reader.Read())
            throw new InvalidDataException("压缩包成员记录字段无效，原数据已保留。");
    }

    // shortcut: schema 21 candidate fingerprints used the outer name; remove when schema 21 migration support ends.
    private static string LegacyArchiveFingerprint(byte[] payload, ResultItem item)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(payload)?.AsObject()
            ?? throw new InvalidDataException("压缩包结果身份无法确认。");
        node["name"] = Path.GetFileName(item.Path);
        node["extension"] = Path.GetExtension(item.Path).ToLowerInvariant();
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(node, Protocol.Json)));
    }

    private static ArchiveMemberReference? CopyArchiveMember(ResultItem item)
    {
        if (item.ArchiveMember is null) return null;
        var member = ArchiveMemberContract.Copy(item.ArchiveMember);
        if (item.IsDirectory || item.DeferredSearch is not null || item.Recheck is not null ||
            ArchiveMemberContract.Describe(member).Name.Length == 0 ||
            !string.Equals(item.Path, member.ContainerPath, StringComparison.Ordinal) ||
            item.Size != member.UncompressedSize || item.Id != ArchiveMemberContract.ResultId(member))
            throw new ArgumentException("压缩包成员记录与来源不一致。");
        return member;
    }

    private static ArchiveMemberReference? ReadArchiveMember(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        try { return JsonSerializer.Deserialize<ArchiveMemberReference>(reader.GetString(ordinal), Protocol.Json)
            ?? throw new InvalidDataException("压缩包成员记录为空，原数据已保留。"); }
        catch (JsonException error) { throw new InvalidDataException("压缩包成员记录无效，原数据已保留。", error); }
    }
}
