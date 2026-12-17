using Search.Contracts;
using System.Collections;
using System.Text.Json;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    // A virtual folder can only belong to a container whose physical path is
    // one of its lexical ancestors. Probe the existing path index first so
    // ordinary folder queries keep their bounded index range.
    private bool HasVirtualFolderCandidates(string job, long boundary, string[] folders, CancellationToken token)
    {
        if (folders.Length == 0) return false;
        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in folders)
        {
            var parent = Path.GetDirectoryName(folder);
            while (!string.IsNullOrEmpty(parent))
            {
                if (ancestors.Add(parent) && ancestors.Count > 512) return true;
                var next = Path.GetDirectoryName(parent);
                if (string.Equals(next, parent, StringComparison.Ordinal)) break;
                parent = next;
            }
        }
        using var command = QueryCommand("SELECT 1 FROM CheckRecord c INDEXED BY ix_check_path WHERE c.JobId=$job AND c.Path=$path COLLATE BINARY AND c.Seq<=$boundary AND (c.MailAttachmentJson IS NOT NULL OR c.ArchiveMemberJson IS NOT NULL) LIMIT 1",
            ("$job", job), ("$path", ""), ("$boundary", boundary));
        foreach (var ancestor in ancestors)
        {
            token.ThrowIfCancellationRequested();
            command.Parameters["$path"].Value = ancestor;
            if (command.ExecuteScalar() is not null) return true;
        }
        return false;
    }

    private static bool MailFolderContains(string sourcePath, string? json, string folder)
    {
        if (json is null) return false;
        var actual = MailFolder(sourcePath, json);
        var prefix = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
        return string.Equals(actual, folder, StringComparison.Ordinal) || actual.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static bool ArchiveFolderContains(string sourcePath, string? json, string folder)
    {
        if (json is null) return false;
        var member = JsonSerializer.Deserialize<ArchiveMemberReference>(json, Protocol.Json)
            ?? throw new InvalidDataException("压缩包成员身份缺失。");
        member = ArchiveMemberContract.Copy(member);
        if (!string.Equals(member.ContainerPath, sourcePath, StringComparison.Ordinal))
            throw new InvalidDataException("压缩包成员与来源不一致。");
        var actual = ArchiveMemberContract.Describe(member).Folder;
        var prefix = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
        return string.Equals(actual, folder, StringComparison.Ordinal) || actual.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static string MailFolder(string sourcePath, string json)
    {
        var attachment = JsonSerializer.Deserialize<MailAttachmentReference>(json, Protocol.Json)
            ?? throw new InvalidDataException("邮件附件身份缺失。");
        attachment = MailAttachmentContract.Copy(attachment);
        if (!string.Equals(attachment.MessagePath, sourcePath, StringComparison.Ordinal))
            throw new InvalidDataException("邮件附件与来源不一致。");
        return MailAttachmentContract.Describe(attachment).Folder;
    }

    private static string ResultDisplayFolder(string path, long isDirectory)
    {
        if (isDirectory != 0)
        {
            if (path.Length > 3 && path[^1] is '\\' or '/') path = path[..^1];
            if (path.Length == 3 && path[1] == ':' && path[2] is '\\' or '/') return "";
        }
        var end = path.LastIndexOfAny(['\\', '/']);
        if (end < 0) return "";
        if (end == 2 && path.Length >= 3 && path[1] == ':') return path[..3];
        return path[..end];
    }

    // The name index contains all versions. Results are only a superset of the
    // normal frozen-boundary query; broad probes fall back to the usual path.
    // Very short and exclusion filters keep the original query without probing.
    private long[]? ProbeSparseName(string jobId, ResultTextFilter[]? filters, CancellationToken token)
    {
        var filter = filters?.FirstOrDefault(value => value.Field == ResultTextField.Name &&
            value.Relation != ResultTextRelation.Exclude && value.Terms.All(term => term.Length >= 2));
        if (filter is null) return null;
        var parameters = new List<(string, object?)> { ("$job", jobId) };
        var where = ResultTextFilterWhere([filter], parameters);
        using var command = QueryCommand("SELECT c.Seq FROM CheckRecord c INDEXED BY ix_check_name WHERE c.JobId=$job" + where + " LIMIT 513", parameters.ToArray());
        using var reader = command.ExecuteReader();
        var candidates = new List<long>();
        while (reader.Read()) { token.ThrowIfCancellationRequested(); candidates.Add(reader.GetInt64(0)); }
        return candidates.Count <= 512 ? candidates.ToArray() : null;
    }

    private sealed record NameMatches(long First, BitArray Bits)
    {
        internal bool Contains(long sequence) => sequence >= First && sequence - First < Bits.Length && Bits[(int)(sequence - First)];
    }

    // The covering name index can evaluate the exact name predicate without loading
    // records. The path projection independently applies revision and scope visibility.
    private NameMatches? BuildNameMatches(string job, long boundary, ResultTextFilter[] filters, CancellationToken token)
    {
        using var start = QueryCommand("SELECT min(Seq) FROM CheckRecord INDEXED BY ix_check_sequence WHERE JobId=$job", ("$job", job));
        const int MaximumSequenceSpan = 32 * 1024 * 1024;
        if (start.ExecuteScalar() is not long first || first <= 0 || first > boundary || boundary - first >= MaximumSequenceSpan)
            return null;

        var parameters = new List<(string, object?)> { ("$job", job), ("$boundary", boundary) };
        var names = ResultTextFilterWhere(filters.Where(filter => filter.Field == ResultTextField.Name).ToArray(), parameters);
        using var command = QueryCommand("SELECT c.Seq FROM CheckRecord c INDEXED BY ix_check_name WHERE c.JobId=$job AND c.Seq<=$boundary" + names,
            parameters.ToArray());
        using var reader = command.ExecuteReader();
        var bits = new BitArray(checked((int)(boundary - first) + 1));
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            bits[checked((int)(reader.GetInt64(0) - first))] = true;
        }
        return new(first, bits);
    }


    private static string ResultTextFilterWhere(ResultTextFilter[]? filters, List<(string, object?)> parameters, bool legacyMailProjection = false)
    {
        if (filters is null) return "";
        var where = "";
        for (var index = 0; index < filters.Length; index++)
        {
            var filter = filters[index];
            var path = legacyMailProjection ? "CASE WHEN c.MailAttachmentJson IS NULL THEN c.PathSearch ELSE coalesce((SELECT p.PathSearch FROM LegacyMailProjection p WHERE p.Seq=c.Seq),c.PathSearch) END" : "c.PathSearch";
            var name = legacyMailProjection ? "CASE WHEN c.MailAttachmentJson IS NULL THEN c.NameSort ELSE coalesce((SELECT p.NameSort FROM LegacyMailProjection p WHERE p.Seq=c.Seq),c.NameSort) END" : "c.NameSort";
            var column = filter.Field == ResultTextField.Name ? "result_name_upper(" + name + ")" : "result_folder(" + path + ",c.IsDirectory)";
            var terms = new string[filter.Terms.Length];
            var pathCandidates = new string[filter.Terms.Length];
            for (var term = 0; term < terms.Length; term++)
            {
                var key = $"$resultText{index}_{term}";
                var value = filter.Terms[term];
                parameters.Add((key, value));
                var exact = $"instr({column},{key})>0";
                terms[term] = filter.Field == ResultTextField.Name ? NameTermPredicate(name, key, value, exact, parameters) : exact;
                pathCandidates[term] = $"instr({path},{key})>0";
            }
            var join = filter.Relation == ResultTextRelation.All ? " AND " : " OR ";
            // PathSearch stores the display path, including virtual mail/archive
            // folders. Exclusions must inspect every row.
            if (filter.Field == ResultTextField.Folder && filter.Relation != ResultTextRelation.Exclude)
                where += " AND (" + string.Join(join, pathCandidates) + ")";
            where += " AND " + (filter.Relation == ResultTextRelation.Exclude ? "NOT " : "") + "(" + string.Join(join, terms) + ")";
        }
        return where;
    }

    private static string NameTermPredicate(string name, string key, string value, string exact, List<(string, object?)> parameters)
    {
        // Invariant uppercase preserves ASCII digits and these unified ideographs.
        // A literal run is therefore required even when the rest of the term needs case matching.
        var start = 0;
        var longest = 0;
        var length = 0;
        for (var index = 0; index < value.Length; index++)
        {
            length = char.IsAsciiDigit(value[index]) || value[index] is >= '\u4e00' and <= '\u9fff' ? length + 1 : 0;
            if (length <= longest) continue;
            longest = length;
            start = index - longest + 1;
        }
        if (longest == value.Length) return $"instr({name},{key})>0";
        if (longest < 2) return exact;
        var literal = key + "Literal";
        parameters.Add((literal, value.Substring(start, longest)));
        return $"CASE WHEN instr({name},{literal})>0 THEN {exact} ELSE 0 END";
    }
}
