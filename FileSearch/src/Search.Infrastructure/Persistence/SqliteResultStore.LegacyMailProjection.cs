using Microsoft.Data.Sqlite;
using Search.Contracts;
using System.Text.Json;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private const string LegacyMailProjectionSchema = "CREATE TABLE LegacyMailProjection(Seq INTEGER NOT NULL PRIMARY KEY REFERENCES CheckRecord(Seq) ON DELETE CASCADE,NameSort TEXT NOT NULL,PathSearch TEXT NOT NULL,MetadataMatches TEXT) STRICT";
    private const string LegacyMailProjectionScopeSchema = "CREATE TABLE LegacyMailProjectionScope(ScopeId TEXT NOT NULL PRIMARY KEY REFERENCES ResultScope(Id) ON DELETE CASCADE) STRICT";

    // This runs in the backed-up schema migration transaction. Old filtered
    // scopes keep the original derived keys; new queries use corrected keys.
    private void UpgradeLegacyMailProjection(SqliteTransaction transaction)
    {
        foreach (var (name, sql) in new[] { ("LegacyMailProjection", LegacyMailProjectionSchema), ("LegacyMailProjectionScope", LegacyMailProjectionScopeSchema) })
        {
            using var existing = Command("SELECT 1 FROM sqlite_schema WHERE name=$name", transaction, ("$name", name));
            if (existing.ExecuteScalar() is not null) throw new InvalidDataException("邮件兼容记录已存在，原数据已保留。");
            Execute(sql + ";", transaction);
        }
        Execute("INSERT INTO LegacyMailProjectionScope(ScopeId) SELECT Id FROM ResultScope;", transaction);
        long after = 0;
        var requests = new Dictionary<string, ScanRequest>(StringComparer.Ordinal);
        ScanRequest RequestFor(string jobId)
        {
            if (requests.TryGetValue(jobId, out var cached)) return cached;
            using var command = Command("SELECT Request FROM Job WHERE Id=$id", transaction, ("$id", jobId));
            var json = command.ExecuteScalar() as string ?? throw new InvalidDataException("邮件结果所属任务缺失，原记录已保留。");
            var request = JsonSerializer.Deserialize<ScanRequest>(json, Protocol.Json) ?? throw new InvalidDataException("邮件结果所属条件无效，原记录已保留。");
            if (requests.Count < 128) requests.Add(jobId, request);
            return request;
        }
        while (true)
        {
            var batch = new List<(ResultItem Item, string Name, string Path, string? Metadata)>();
            using (var command = Command($"SELECT {Columns},c.Locations,c.NameSort,c.PathSearch FROM CheckRecord c WHERE c.MailAttachmentJson IS NOT NULL AND c.Seq>$after ORDER BY c.Seq LIMIT 256", transaction, ("$after", after)))
            using (var reader = command.ExecuteReader())
                while (reader.Read()) batch.Add((ReadItem(reader, validateMetadata: false), reader.GetString(30), reader.GetString(31), reader.IsDBNull(15) ? null : reader.GetString(15)));
            if (batch.Count == 0) break;
            foreach (var (item, oldName, oldPath, oldMetadata) in batch)
            {
                _ = MailAttachmentContract.CopyResult(item);
                var name = item.Name;
                var path = item.DisplayPath.ToUpperInvariant();
                if (oldName == name && oldPath == path)
                {
                    _ = CopyMetadataMatches(item);
                    continue;
                }
                var raw = item.MailAttachment!.Name;
                var separator = Math.Max(raw.LastIndexOf('/'), raw.LastIndexOf('\\'));
                var legacyName = raw[(separator + 1)..];
                var legacyPath = (item.DisplayFolder + "\\" + legacyName).ToUpperInvariant();
                if (!string.Equals(oldName, legacyName, StringComparison.Ordinal) || !string.Equals(oldPath, legacyPath, StringComparison.Ordinal))
                    throw new InvalidDataException("邮件历史检索信息与已知格式不符，原记录已保留。");
                var request = RequestFor(item.JobId);
                if (UsesFileName(request) || item.MetadataMatches is { Sources: var sources } && (sources & MatchSource.FileName) != 0)
                {
                    // Keep the historical spelling and evidence intact. The
                    // projection row also identifies this legacy presentation.
                    var legacyItem = item with { LegacyMailName = true };
                    _ = CopyMetadataMatches(legacyItem, request);
                    Execute("INSERT INTO LegacyMailProjection(Seq,NameSort,PathSearch,MetadataMatches) VALUES($seq,$name,$path,$metadata)", transaction,
                        ("$seq", item.Sequence), ("$name", oldName), ("$path", oldPath), ("$metadata", oldMetadata));
                    continue;
                }
                var translated = TranslateLegacyMailEvidence(item, item.MetadataMatches, legacyName);
                if (translated is not null)
                    _ = CopyMetadataMatches(item with { MetadataMatches = translated }, request);
                Execute("INSERT INTO LegacyMailProjection(Seq,NameSort,PathSearch,MetadataMatches) VALUES($seq,$name,$path,$metadata)", transaction,
                    ("$seq", item.Sequence), ("$name", oldName), ("$path", oldPath), ("$metadata", oldMetadata));
                if (Execute("UPDATE CheckRecord SET NameSort=$name,PathSearch=$path,MetadataMatches=$metadata WHERE Seq=$seq", transaction,
                    ("$seq", item.Sequence), ("$name", name), ("$path", path), ("$metadata", translated is null ? null : JsonSerializer.Serialize(translated, Protocol.Json))) != 1)
                    throw new InvalidDataException("邮件检索信息未能完整更新，原记录已保留。");
            }
            after = batch[^1].Item.Sequence;
        }
        ValidateLegacyMailProjection(transaction);
        Execute("PRAGMA user_version=51;", transaction);
    }

    private void ValidateLegacyMailProjection(SqliteTransaction transaction)
    {
        foreach (var (name, expected) in new[] { ("LegacyMailProjection", LegacyMailProjectionSchema), ("LegacyMailProjectionScope", LegacyMailProjectionScopeSchema) })
        {
            using var command = Command("SELECT sql FROM sqlite_schema WHERE type='table' AND name=$name", transaction, ("$name", name));
            if (command.ExecuteScalar() is not string actual || !string.Equals(actual.Trim(), expected, StringComparison.Ordinal) ||
                Convert.ToInt64(Scalar("SELECT count(*) FROM sqlite_schema WHERE type='trigger' AND tbl_name=$name", transaction, ("$name", name))) != 0 ||
                Convert.ToInt64(Scalar("SELECT count(*) FROM pragma_index_list($name)", transaction, ("$name", name))) != (name == "LegacyMailProjection" ? 0 : 1))
                throw new InvalidDataException("邮件历史兼容数据无效，原记录已保留。");
        }
        if (Convert.ToInt64(Scalar("""
            SELECT EXISTS(SELECT 1 FROM LegacyMailProjection p LEFT JOIN CheckRecord c ON c.Seq=p.Seq WHERE c.Seq IS NULL OR c.MailAttachmentJson IS NULL)
                OR EXISTS(SELECT 1 FROM LegacyMailProjectionScope p LEFT JOIN ResultScope s ON s.Id=p.ScopeId WHERE s.Id IS NULL)
            """, transaction)) != 0) throw new InvalidDataException("邮件历史兼容引用无效，原记录已保留。");
        using var records = Command($"SELECT {Columns},c.Locations,c.NameSort,c.PathSearch,p.NameSort,p.PathSearch,p.MetadataMatches FROM LegacyMailProjection p JOIN CheckRecord c ON c.Seq=p.Seq ORDER BY p.Seq", transaction);
        using var reader = records.ExecuteReader();
        while (reader.Read())
        {
            var item = ReadItem(reader);
            _ = MailAttachmentContract.CopyResult(item);
            var raw = item.MailAttachment!.Name;
            var oldName = raw[(Math.Max(raw.LastIndexOf('/'), raw.LastIndexOf('\\')) + 1)..];
            var oldPath = (item.DisplayFolder + "\\" + oldName).ToUpperInvariant();
            if (oldName != " " + MailAttachmentContract.Describe(item.MailAttachment).Name ||
                reader.GetString(30) != item.Name || reader.GetString(31) != item.DisplayPath.ToUpperInvariant() ||
                reader.GetString(32) != oldName || reader.GetString(33) != oldPath)
                throw new InvalidDataException("邮件历史兼容记录不一致，原记录已保留。");
            var oldMetadata = reader.IsDBNull(34) ? null : JsonSerializer.Deserialize<MetadataMatchEvidence>(reader.GetString(34), Protocol.Json)
                ?? throw new InvalidDataException("邮件历史命中记录无效，原记录已保留。");
            var translated = item.LegacyMailName ? oldMetadata : TranslateLegacyMailEvidence(item, oldMetadata, oldName);
            if (JsonSerializer.Serialize(translated, Protocol.Json) != JsonSerializer.Serialize(item.MetadataMatches, Protocol.Json))
                throw new InvalidDataException("邮件历史命中位置不一致，原记录已保留。");
        }
    }

    private static MetadataMatchEvidence? TranslateLegacyMailEvidence(ResultItem item, MetadataMatchEvidence? evidence, string oldName)
    {
        if (evidence is null) return null;
        if (oldName != " " + item.Name || evidence.Locations is null)
            throw new InvalidDataException("邮件历史文件名无法安全换算，原记录已保留。");
        // Stored locations can be truncated; translating the visible offsets
        // alone cannot prove that the removed leading space did not contribute
        // other filename matches or counts. Keep the original database intact.
        if ((evidence.Sources & MatchSource.FileName) != 0)
            throw new InvalidDataException("邮件历史文件名命中无法完整确认，无法安全升级；原记录和备份已保留。");
        try { return CopyMetadataMatches(item with { MetadataMatches = evidence }); }
        catch (ArgumentException error) { throw new InvalidDataException("邮件历史命中依据无效，原记录已保留。", error); }
    }

    private static bool UsesFileName(ScanRequest request)
    {
        if (!string.IsNullOrEmpty(request.NameContains) || request.NameCondition is not null) return true;
        if (request.SelectedRules is null) throw new InvalidDataException("邮件历史规则缺失，原记录已保留。");
        var pending = new Stack<RuleCondition>();
        if (request.Content is not null) pending.Push(request.Content);
        foreach (var rule in request.SelectedRules)
        {
            if (rule is null || rule.Condition is null) throw new InvalidDataException("邮件历史规则无效，原记录已保留。");
            if (rule.NameOnly || rule.NameCondition is not null) return true;
            pending.Push(rule.Condition);
        }
        var visited = 0;
        while (pending.TryPop(out var condition))
        {
            if (++visited > 4096 || condition.Children is null) throw new InvalidDataException("邮件历史条件无法确认，原记录已保留。");
            if (condition.IncludeFileName) return true;
            foreach (var child in condition.Children)
            {
                if (child is null) throw new InvalidDataException("邮件历史条件无效，原记录已保留。");
                pending.Push(child);
            }
        }
        return false;
    }
}
