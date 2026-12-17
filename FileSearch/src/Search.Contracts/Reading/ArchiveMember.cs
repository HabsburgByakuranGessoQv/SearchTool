using System.Text.Json.Serialization;

namespace Search.Contracts;

public enum ArchiveMemberRoute { ExpandedCompoundTar = 1 }

/// <summary>Identifies one archive entry without interpreting its name as a local path.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ArchiveMemberReference
{
    [JsonRequired] public string ContainerPath { get; init; } = "";
    [JsonRequired] public string ContainerSha256 { get; init; } = "";
    [JsonRequired] public int EntryIndex { get; init; }
    [JsonRequired] public string EntryName { get; init; } = "";
    [JsonRequired] public long UncompressedSize { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArchiveMemberRoute? Route { get; init; }
}

public static class ArchiveMemberContract
{
    public const string RetiredReason = "压缩包内容已重新检查，原项目不再属于当前结果。";
    public static bool IsRetired(ResultItem item) => item.Coverage == ReadCoverage.Excluded && item.Reason == RetiredReason;

    // Keep the historical identifier spelling stable so older problem records remain addressable.
    public static string ContainerIssueId(string path) => ContainerIssueId(path, null);

    public static string ContainerIssueId(string path, ArchiveMemberRoute? route)
    {
        if (string.IsNullOrEmpty(path) || !PreviewLayoutContract.WellFormed(path) || !ValidRoute(path, route))
            throw new ArgumentException("压缩包路径无效。", nameof(path));
        var identity = route is null ? "archive-issue-v1\\0" + path : "archive-issue-v2\\0" + (int)route.Value + "\\0" + path;
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(identity)));
    }

    // Bind identity to exact source spelling and archive content; archive names remain opaque text.
    public static string ResultId(ArchiveMemberReference value)
    {
        var member = Validate(value);
        using var data = new MemoryStream();
        using (var writer = new BinaryWriter(data, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(member.Route is null ? "archive-member-v1" : "archive-member-v2");
            writer.Write(member.ContainerPath);
            writer.Write(member.ContainerSha256);
            writer.Write(member.EntryIndex);
            writer.Write(member.EntryName);
            writer.Write(member.UncompressedSize);
            if (member.Route is { } route) writer.Write((int)route);
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data.GetBuffer().AsSpan(0, checked((int)data.Length))));
    }

    public static (string Name, string Folder, string FullPath) Describe(ArchiveMemberReference value)
    {
        var member = Copy(value);
        var spelling = member.EntryName.Replace('/', '\\');
        var separator = spelling.LastIndexOf('\\');
        var name = spelling[(separator + 1)..];
        var folder = separator < 0 ? member.ContainerPath : member.ContainerPath + "\\" + spelling[..separator];
        return (name, folder, member.ContainerPath + "\\" + spelling);
    }

    // Until member-specific actions are available, never pass the containing archive as the member.
    public static void RequireOrdinaryResult(ResultItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.ArchiveMember is not null) throw new IOException("压缩包内项目暂不能执行此操作。");
        if (item.MailAttachment is not null) throw new IOException("邮件附件暂不能执行此操作。");
    }

    // Filesystem access and archive format validation remain the reader's responsibility.
    public static ArchiveMemberReference Copy(ArchiveMemberReference value)
        => Validate(value);

    private static ArchiveMemberReference Validate(ArchiveMemberReference value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (string.IsNullOrWhiteSpace(value.ContainerPath) || value.ContainerPath.Length > 32767 ||
            value.ContainerPath.IndexOf('\0') >= 0 || !PreviewLayoutContract.WellFormed(value.ContainerPath) || !Path.IsPathFullyQualified(value.ContainerPath) ||
            value.ContainerPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            value.ContainerSha256 is not { Length: 64 } || value.ContainerSha256.Any(character => !Uri.IsHexDigit(character)) ||
            value.EntryIndex < 0 || value.UncompressedSize < 0 || string.IsNullOrEmpty(value.EntryName) ||
            value.EntryName.Length > 32767 || value.EntryName.IndexOf('\0') >= 0 || !PreviewLayoutContract.WellFormed(value.EntryName) ||
            !ValidRoute(value.ContainerPath, value.Route))
            throw new ArgumentException("压缩包成员信息无效，请重新扫描。");
        return value with { ContainerSha256 = value.ContainerSha256.ToUpperInvariant() };
    }

    public static bool IsCompoundTarPath(string path) =>
        path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase);

    private static bool ValidRoute(string path, ArchiveMemberRoute? route) => route is null ||
        route == ArchiveMemberRoute.ExpandedCompoundTar && IsCompoundTarPath(path);
}
