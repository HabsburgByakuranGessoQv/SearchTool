using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LinkedFileIdentity(
    [property: JsonRequired] ulong Volume,
    [property: JsonRequired] ulong Low,
    [property: JsonRequired] ulong High);

// Independent file-source identity. Not a text-extraction route, current permission, or saved open command.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LinkedFileSource(
    [property: JsonRequired] int Format,
    [property: JsonRequired] string ScopePath,
    [property: JsonRequired] string LinkPath,
    [property: JsonRequired] string RelativePath,
    [property: JsonRequired] LinkedFileIdentity ScopeIdentity,
    [property: JsonRequired] LinkedFileIdentity LinkIdentity,
    [property: JsonRequired] LinkedFileIdentity DirectoryIdentity,
    [property: JsonRequired] LinkedFileIdentity FileIdentity,
    [property: JsonRequired] long SourceBytes,
    [property: JsonRequired] string SourceSha256);

public static class LinkedFileSourceContract
{
    // Pure spelling validation, shared by intent freezing; never opens or authorizes a path.
    public static void ValidateScopePath(string path) => ValidatePath(path, true, allowRoot: true);
    public static bool IsDriveRoot(string? path) => path is { Length: 3 } &&
        char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';
    public const int Format = 1;
    public const int MaximumJsonBytes = 262144;

    public static void Validate(LinkedFileSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Format != Format || source.SourceBytes is < 0 or > 1024L * 1024 * 1024 ||
            source.SourceSha256 is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit)) throw Invalid();
        ValidatePath(source.ScopePath, true, allowRoot: true); ValidatePath(source.LinkPath, true); ValidatePath(source.RelativePath, false);
        ValidatePath(source.LinkPath + "\\" + source.RelativePath, true);
        if (!source.LinkPath.StartsWith(source.ScopePath.EndsWith('\\') ? source.ScopePath : source.ScopePath + "\\", StringComparison.Ordinal)) throw Invalid();
        foreach (var identity in new[] { source.ScopeIdentity, source.LinkIdentity, source.DirectoryIdentity, source.FileIdentity })
            if (identity is null || identity.Volume == 0 || identity.Low == 0 && identity.High == 0 ||
                identity.Volume != source.ScopeIdentity.Volume) throw Invalid();
    }

    public static string AliasPath(LinkedFileSource source)
    { Validate(source); return source.LinkPath + "\\" + source.RelativePath; }

    public static void ValidateResult(ResultItem item)
    {
        if (item.LinkedSource is not { } source) return;
        Validate(source);
        if (item.Path != AliasPath(source) || item.Size != source.SourceBytes ||
            !string.Equals(item.SourceHash, source.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
            item.IsDirectory || item.ArchiveMember is not null || item.MailAttachment is not null ||
            item.SelectedContentSource is not null || item.JointContentRejection is not null ||
            item.DeferredSearch is not null || item.FileHashes is not null || item.Provider != "text")
            throw new ArgumentException("链接文件来源与结果身份或读取路线不一致。");
        _ = LinkedFileSourceCodec.Write(source);
    }

    // String-only checks. Never call filesystem normalization or resolve historical paths here.
    private static void ValidatePath(string path, bool absolute, bool allowRoot = false)
    {
        if (path is null || path.Length is < 1 or > 32700 || path.Any(char.IsControl)) throw Invalid();
        var tail = path;
        if (absolute)
        {
            if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\') throw Invalid();
            tail = path[3..];
            if (tail.Length == 0 && allowRoot) return;
        }
        if (tail.IndexOfAny(['/', ':', '*', '?', '"', '<', '>', '|']) >= 0) throw Invalid();
        var parts = tail.Split('\\');
        if (parts.Length > 128) throw Invalid();
        foreach (var part in parts)
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')) throw Invalid();
            for (var index = 0; index < part.Length; index++)
                if (char.IsSurrogate(part[index]) && (!char.IsHighSurrogate(part[index]) || ++index >= part.Length || !char.IsLowSurrogate(part[index])))
                    throw Invalid();
        }
    }

    private static ArgumentException Invalid() => new("链接文件来源版本、路径或物理身份无效。");
}

public static class LinkedFileSourceCodec
{
    private static readonly JsonSerializerOptions Options = new()
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false, MaxDepth = 4 };

    public static string Write(LinkedFileSource source)
    {
        LinkedFileSourceContract.Validate(source);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(source, Options);
        if (bytes.Length > LinkedFileSourceContract.MaximumJsonBytes) throw new ArgumentException("链接来源超过保存预算。");
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    public static LinkedFileSource Read(string text)
    {
        if (text is null || text.Length > LinkedFileSourceContract.MaximumJsonBytes ||
            System.Text.Encoding.UTF8.GetByteCount(text) > LinkedFileSourceContract.MaximumJsonBytes)
            throw new InvalidDataException("链接来源超过保存预算。");
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 4 });
        Unique(document.RootElement);
        var source = document.RootElement.Deserialize<LinkedFileSource>(Options) ?? throw new InvalidDataException("链接来源缺失。");
        LinkedFileSourceContract.Validate(source); return source;
    }

    private static void Unique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (names.Count >= 12 || property.Name.Length > 32 || !names.Add(property.Name))
                    throw new InvalidDataException("链接来源字段重复或超限。");
                Unique(property.Value);
            }
        }
        else if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            throw new InvalidDataException("链接来源字段类型无效。");
    }
}
