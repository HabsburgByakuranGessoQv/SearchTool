using System.Text.Json;
using Search.Contracts;

namespace Search.Infrastructure.Reading;

internal sealed record ArchiveListedEntry(int Index, string Name, long Size, long CompressedSize,
    bool Directory, bool Link, bool Encrypted, bool NameUncertain)
{
    internal DateTimeOffset? ModifiedUtc { get; init; }
    internal DateTimeOffset? CreatedUtc { get; init; }
    internal DateTimeOffset? AccessedUtc { get; init; }
    internal FileAttributes? DosAttributes { get; init; }
}
internal sealed record ArchiveListing(ArchiveListedEntry[] Entries, bool Partial);
internal sealed record ArchiveBatchEntry(ArchiveMemberReference Member, string? File, string? Failure);

/// <summary>Validates an isolated worker's reply before using any member identity or output name.</summary>
internal static class ArchiveWorkerProtocol
{
    internal static ArchiveListing ReadListing(JsonElement root, string requestId, string sourceHash, int maximum)
    {
        if (maximum is < 1 or > 100000) throw Invalid();
        var status = Envelope(root, requestId, sourceHash);
        if (status == "failed") ThrowFailure(root);
        var partial = status == "partial";
        if (status is not ("complete" or "partial")) throw Invalid();
        Fields(root, partial ? ["protocol", "requestId", "terminal", "status", "sourceHash", "reason", "entries"] :
            ["protocol", "requestId", "terminal", "status", "sourceHash", "entries"]);
        if (partial && String(root, "reason") != "EntryLimitReached") throw Invalid();
        var values = root.GetProperty("entries");
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > maximum) throw Invalid();
        var entries = new List<ArchiveListedEntry>();
        var nameCharacters = 0;
        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.Object) throw Invalid();
            var hasTimes = value.TryGetProperty("modifiedUtcMillis", out _);
            var hasAttributes = value.TryGetProperty("dosAttributes", out _);
            Fields(value, hasAttributes
                ? ["index", "name", "size", "compressedSize", "directory", "link", "encrypted", "nameUncertain", "modifiedUtcMillis", "createdUtcMillis", "accessedUtcMillis", "dosAttributes"]
                : hasTimes
                    ? ["index", "name", "size", "compressedSize", "directory", "link", "encrypted", "nameUncertain", "modifiedUtcMillis", "createdUtcMillis", "accessedUtcMillis"]
                    : ["index", "name", "size", "compressedSize", "directory", "link", "encrypted", "nameUncertain"]);
            var index = Int(value, "index"); var name = String(value, "name");
            var size = Long(value, "size"); var compressed = Long(value, "compressedSize");
            var directory = Bool(value, "directory"); var link = Bool(value, "link");
            var encrypted = Bool(value, "encrypted"); var uncertain = Bool(value, "nameUncertain");
            if (index != entries.Count || string.IsNullOrEmpty(name) || name.Length > 32767 || name.Contains('\0') ||
                !PreviewLayoutContract.WellFormed(name) || size < -1 || compressed < -1 || name.Contains('\ufffd') && !uncertain ||
                name.Length > 1000000 - nameCharacters) throw Invalid();
            nameCharacters += name.Length;
            entries.Add(new(index, name, size, compressed, directory, link, encrypted, uncertain)
            {
                ModifiedUtc = hasTimes ? OptionalTime(value, "modifiedUtcMillis") : null,
                CreatedUtc = hasTimes ? OptionalTime(value, "createdUtcMillis") : null,
                AccessedUtc = hasTimes ? OptionalTime(value, "accessedUtcMillis") : null,
                DosAttributes = hasAttributes ? OptionalAttributes(value) : null
            });
        }
        return new(entries.ToArray(), partial);
    }

    internal static string ReadExtractedFile(JsonElement root, string requestId, ArchiveMemberReference member)
    {
        member = ArchiveMemberContract.Copy(member);
        var status = Envelope(root, requestId, member.ContainerSha256);
        if (status == "failed") ThrowFailure(root);
        if (status != "complete") throw Invalid();
        Fields(root, ["protocol", "requestId", "terminal", "status", "sourceHash", "index", "name", "nameUncertain", "size", "file"]);
        var name = String(root, "name"); var uncertain = Bool(root, "nameUncertain");
        var file = String(root, "file");
        if (Int(root, "index") != member.EntryIndex || name != member.EntryName || Long(root, "size") != member.UncompressedSize ||
            name.Contains('\ufffd') && !uncertain || file != "member-" + requestId + ".bin") throw Invalid();
        return file;
    }

    internal static ArchiveBatchEntry[] ReadBatch(JsonElement root, string requestId, IReadOnlyList<ArchiveMemberReference> members, long memberLimit, long totalLimit)
    {
        if (memberLimit is < 1 or > 1073741824 || totalLimit is < 1 or > 1073741824 || members.Count is < 1 or > 256) throw Invalid();
        var expected = new Dictionary<int, ArchiveMemberReference>();
        foreach (var original in members)
        {
            var member = ArchiveMemberContract.Copy(original);
            if (member.EntryIndex >= 100000 || !expected.TryAdd(member.EntryIndex, member) ||
                !string.Equals(member.ContainerSha256, members[0].ContainerSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(member.ContainerPath, members[0].ContainerPath, StringComparison.Ordinal) || member.Route != members[0].Route) throw Invalid();
        }
        var status = Envelope(root, requestId, members[0].ContainerSha256);
        if (status == "failed") ThrowFailure(root);
        if (status != "complete") throw Invalid();
        Fields(root, ["protocol", "requestId", "terminal", "status", "sourceHash", "entries"]);
        var values = root.GetProperty("entries");
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() != expected.Count) throw Invalid();
        var results = new List<ArchiveBatchEntry>(expected.Count); long total = 0;
        foreach (var value in values.EnumerateArray())
        {
            var index = Int(value, "index");
            if (!expected.Remove(index, out var member)) throw Invalid();
            var entryStatus = String(value, "status");
            if (entryStatus == "failed")
            {
                Fields(value, ["index", "status", "reason"]);
                var reason = String(value, "reason");
                if (reason is not ("UnsupportedMember" or "ContentLimitReached" or "CorruptMember" or "ArchiveReadFailed")) throw Invalid();
                results.Add(new(member, null, reason));
                continue;
            }
            if (entryStatus != "complete") throw Invalid();
            Fields(value, ["index", "status", "name", "nameUncertain", "size", "file"]);
            var name = String(value, "name"); var uncertain = Bool(value, "nameUncertain");
            var file = String(value, "file");
            if (name != member.EntryName || Long(value, "size") != member.UncompressedSize || member.UncompressedSize > memberLimit ||
                member.UncompressedSize > totalLimit - total || name.Contains('\ufffd') && !uncertain ||
                file != "member-" + requestId + "-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bin") throw Invalid();
            total += member.UncompressedSize;
            results.Add(new(member, file, null));
        }
        if (expected.Count != 0) throw Invalid();
        return results.ToArray();
    }

    private static string Envelope(JsonElement root, string requestId, string sourceHash)
    {
        if (requestId is not { Length: 32 } || requestId.Any(character => !char.IsAsciiHexDigitLower(character)) ||
            sourceHash is not { Length: 64 } || sourceHash.Any(character => !Uri.IsHexDigit(character)) || root.ValueKind != JsonValueKind.Object ||
            Int(root, "protocol") != 1 || String(root, "requestId") != requestId || !Bool(root, "terminal")) throw Invalid();
        var status = String(root, "status");
        if ((status != "failed" || root.TryGetProperty("sourceHash", out _)) &&
            !string.Equals(String(root, "sourceHash"), sourceHash, StringComparison.OrdinalIgnoreCase)) throw Invalid();
        return status;
    }

    private static void ThrowFailure(JsonElement root)
    {
        var hasHash = root.TryGetProperty("sourceHash", out _);
        Fields(root, hasHash ? ["protocol", "requestId", "terminal", "status", "sourceHash", "reason"] :
            ["protocol", "requestId", "terminal", "status", "reason"]);
        var reason = String(root, "reason");
        if (reason is not ("SourceChanged" or "PasswordRequired" or "InvalidEntryLimit" or "InvalidEntryName" or "InvalidMemberLimit" or
            "UnsupportedMember" or "ContentLimitReached" or "CorruptMember" or "ArchiveReadFailed")) throw Invalid();
        throw new IOException(reason == "PasswordRequired" ? "压缩包需要密码，本次未读取。" :
            reason == "SourceChanged" ? "压缩包已变化，请重新扫描。" :
            reason == "ContentLimitReached" ? "压缩包成员超过本次读取限额。" : "压缩包或其中的成员无法读取。");
    }

    private static void Fields(JsonElement value, string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject()) if (!names.Add(property.Name) || !expected.Contains(property.Name, StringComparer.Ordinal)) throw Invalid();
        if (names.Count != expected.Length) throw Invalid();
    }
    private static FileAttributes? OptionalAttributes(JsonElement value)
    {
        if (!value.TryGetProperty("dosAttributes", out var item)) throw Invalid();
        if (item.ValueKind == JsonValueKind.Null) return null;
        if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var attributes) || attributes < 0 || (attributes & ~0x27) != 0)
            throw Invalid();
        return (FileAttributes)attributes;
    }
    private static DateTimeOffset? OptionalTime(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var item)) throw Invalid();
        if (item.ValueKind == JsonValueKind.Null) return null;
        if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out var milliseconds)) throw Invalid();
        try { return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds); }
        catch (ArgumentOutOfRangeException) { throw Invalid(); }
    }
    private static string String(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString()! : throw Invalid();
    private static int Int(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number) ? number : throw Invalid();
    private static long Long(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var number) ? number : throw Invalid();
    private static bool Bool(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind is JsonValueKind.True or JsonValueKind.False ? item.GetBoolean() : throw Invalid();
    private static InvalidDataException Invalid() => new("压缩包读取结果无效，请重新扫描。");
}
