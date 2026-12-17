using System.Text.Json;
using Search.Contracts;

namespace Search.Infrastructure.Reading;

internal sealed record MailAttachmentEntry(int Index, string Name, long Size);
internal sealed record MailAttachmentListing(MailAttachmentEntry[] Entries, bool Partial);
internal sealed record MailAttachmentBatchEntry(MailAttachmentReference Member, string File);

internal static class MailAttachmentWorkerProtocol
{
    internal static MailAttachmentListing ReadListing(JsonElement root, string requestId, string sourceHash, long maximum, string? messagePath = null) =>
        ReadEntries(root, requestId, sourceHash, maximum, extract: false, messagePath: messagePath);

    internal static string ReadExtractedFile(JsonElement root, string requestId, MailAttachmentReference reference, long maximum)
    {
        var expected = MailAttachmentContract.Copy(reference);
        var entries = ReadEntries(root, requestId, expected.MessageSha256, maximum, extract: true, messagePath: expected.MessagePath).Entries;
        var match = entries.SingleOrDefault(entry => entry.Index == expected.PartIndex);
        var file = String(root, "file");
        if (match is null || match.Name != expected.Name || match.Size != expected.DecodedSize ||
            file != "attachment-" + requestId + ".bin") throw Invalid();
        return file;
    }

    internal static MailAttachmentBatchEntry[] ReadBatch(JsonElement root, string requestId, IReadOnlyList<MailAttachmentReference> members,
        long maximum, long totalMaximum)
    {
        if (members.Count is < 1 or > MailAttachmentContract.MaximumParts || totalMaximum is < 1 or > 134217728) throw Invalid();
        var expected = new Dictionary<int, MailAttachmentReference>();
        foreach (var original in members)
        {
            var member = MailAttachmentContract.Copy(original);
            if (member.PartIndex >= MailAttachmentContract.PartIndexLimit(member.MessagePath) || !expected.TryAdd(member.PartIndex, member) ||
                !string.Equals(member.MessagePath, members[0].MessagePath, StringComparison.Ordinal) ||
                !string.Equals(member.MessageSha256, members[0].MessageSha256, StringComparison.OrdinalIgnoreCase)) throw Invalid();
        }
        var entries = ReadEntries(root, requestId, members[0].MessageSha256, maximum, extract: false, expected, totalMaximum, members[0].MessagePath).Entries;
        return entries.Where(entry => expected.ContainsKey(entry.Index)).Select(entry =>
            new MailAttachmentBatchEntry(expected[entry.Index], "attachment-" + requestId + "-" + entry.Index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bin")).ToArray();
    }

    private static MailAttachmentListing ReadEntries(JsonElement root, string requestId, string sourceHash, long maximum, bool extract,
        IReadOnlyDictionary<int, MailAttachmentReference>? batch = null, long totalMaximum = 134217728, string? messagePath = null)
    {
        if (requestId is not { Length: 32 } || requestId.Any(character => !char.IsAsciiHexDigitLower(character)) ||
            sourceHash is not { Length: 64 } || sourceHash.Any(character => !Uri.IsHexDigit(character)) || maximum is < 1 or > 134217728 ||
            root.ValueKind != JsonValueKind.Object || Int(root, "protocol") != 1 || String(root, "requestId") != requestId ||
            !root.TryGetProperty("terminal", out var terminal) || terminal.ValueKind != JsonValueKind.True) throw Invalid();
        var status = String(root, "status");
        if (status == "failed")
        {
            Fields(root, ["protocol", "requestId", "terminal", "status", "reason"]);
            if (String(root, "reason") != "MailAttachmentReadFailed") throw Invalid();
            throw new IOException("邮件附件无法读取，请检查邮件后重试。");
        }
        if (status is not ("complete" or "partial") || !string.Equals(String(root, "sourceHash"), sourceHash, StringComparison.OrdinalIgnoreCase)) throw Invalid();
        var partial = status == "partial";
        if (messagePath is not null && MailAttachmentContract.IsPstPath(messagePath) && !partial) throw Invalid();
        Fields(root, extract
            ? partial ? ["protocol", "requestId", "terminal", "status", "sourceHash", "entries", "file", "reason"]
                : ["protocol", "requestId", "terminal", "status", "sourceHash", "entries", "file"]
            : partial ? ["protocol", "requestId", "terminal", "status", "sourceHash", "entries", "reason"]
                : ["protocol", "requestId", "terminal", "status", "sourceHash", "entries"]);
        if (partial && String(root, "reason") != "PartialInventory") throw Invalid();
        var values = root.GetProperty("entries");
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > (messagePath is null ? MailAttachmentContract.MaximumParts : MailAttachmentContract.InventoryPartLimit(messagePath))) throw Invalid();
        var entries = new List<MailAttachmentEntry>(); long total = 0, selectedTotal = 0; int previous = -1, selectedCount = 0, nameCharacters = 0;
        foreach (var value in values.EnumerateArray())
        {
            var index = Int(value, "index");
            var selected = batch is not null && batch.ContainsKey(index);
            Fields(value, selected ? ["index", "name", "size", "file"] : ["index", "name", "size"]);
            var name = String(value, "name"); var size = Long(value, "size");
            if (index <= previous || index >= (messagePath is null ? MailAttachmentContract.MaximumParts : MailAttachmentContract.PartIndexLimit(messagePath)) || string.IsNullOrEmpty(name) || name.Length > 32767 || name.Contains('\0') ||
                name.Contains('\ufffd') || !PreviewLayoutContract.WellFormed(name) || size < 0 || size > maximum || size > 134217728 - total) throw Invalid();
            if (name.Length > 1000000 - nameCharacters) throw Invalid();
            nameCharacters += name.Length;
            if (selected)
            {
                var expected = batch![index];
                if (name != expected.Name || size != expected.DecodedSize || size > totalMaximum - selectedTotal ||
                    String(value, "file") != "attachment-" + requestId + "-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bin") throw Invalid();
                selectedTotal += size; selectedCount++;
            }
            entries.Add(new(index, name, size)); previous = index; total += size;
        }
        if (batch is not null && selectedCount != batch.Count) throw Invalid();
        return new(entries.ToArray(), partial);
    }

    private static void Fields(JsonElement value, string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!names.Add(property.Name) || !expected.Contains(property.Name, StringComparer.Ordinal)) throw Invalid();
        if (names.Count != expected.Length) throw Invalid();
    }
    private static string String(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString()! : throw Invalid();
    private static int Int(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number) ? number : throw Invalid();
    private static long Long(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var number) ? number : throw Invalid();
    private static InvalidDataException Invalid() => new("邮件附件读取结果无效，请重新扫描。");
}
