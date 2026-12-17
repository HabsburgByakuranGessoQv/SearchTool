using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Search.Contracts;

/// <summary>Identifies one decoded attachment within a specific unchanged local mail source.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MailAttachmentReference
{
    [JsonRequired] public string MessagePath { get; init; } = "";
    [JsonRequired] public string MessageSha256 { get; init; } = "";
    [JsonRequired] public int PartIndex { get; init; }
    [JsonRequired] public string Name { get; init; } = "";
    [JsonRequired] public long DecodedSize { get; init; }
}

public static class MailAttachmentContract
{
    // Single-message MIME positions and per-operation batches keep the original bound.
    public const int MaximumParts = 256;
    public const int MaximumMailboxMessages = 10000;
    public const int MaximumMailboxPartIndex = MaximumMailboxMessages * MaximumParts;
    public const int MaximumMailboxInventoryParts = 10000;
    public static bool IsPstPath(string path) => string.Equals(Path.GetExtension(path), ".pst", StringComparison.OrdinalIgnoreCase);
    public static bool IsMailboxPath(string path) => IsPstPath(path) || string.Equals(Path.GetExtension(path), ".mbox", StringComparison.OrdinalIgnoreCase);
    public static int PartIndexLimit(string path) => IsMailboxPath(path) ? MaximumMailboxPartIndex : MaximumParts;
    public static int InventoryPartLimit(string path) => IsMailboxPath(path) ? MaximumMailboxInventoryParts : MaximumParts;
    public const string RetiredReason = "邮件附件已重新检查，原项目不再属于当前结果。";
    public static bool IsRetired(ResultItem item) => item.Coverage == ReadCoverage.Excluded && item.Reason == RetiredReason;

    public static string InventoryIssueId(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path + "\\mail-attachments"))));
    }

    public static MailAttachmentReference Copy(MailAttachmentReference value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (string.IsNullOrWhiteSpace(value.MessagePath) || value.MessagePath.Length > 32767 ||
            value.MessagePath.IndexOf('\0') >= 0 || !PreviewLayoutContract.WellFormed(value.MessagePath) ||
            !Path.IsPathFullyQualified(value.MessagePath) || value.MessagePath.StartsWith(@"\\", StringComparison.Ordinal) ||
            value.MessageSha256 is not { Length: 64 } || value.MessageSha256.Any(character => !Uri.IsHexDigit(character)) ||
            value.PartIndex < 0 || value.PartIndex >= PartIndexLimit(value.MessagePath) || value.DecodedSize < 0 || string.IsNullOrEmpty(value.Name) || value.Name.Length > 32767 ||
            value.Name.IndexOf('\0') >= 0 || !PreviewLayoutContract.WellFormed(value.Name))
            throw new ArgumentException("邮件附件信息无效，请重新扫描。");
        if (IsMailboxPath(value.MessagePath) && !value.Name.StartsWith(MailboxLabel(value.PartIndex) + " / ", StringComparison.Ordinal))
            throw new ArgumentException("邮箱附件与原邮件序号不一致，请重新扫描。");
        if (IsPstPath(value.MessagePath)) _ = PstMailboxLabel(value);
        return value with { MessageSha256 = value.MessageSha256.ToUpperInvariant() };
    }

    public static string ResultId(MailAttachmentReference value)
    {
        var attachment = Copy(value);
        using var data = new MemoryStream();
        using (var writer = new BinaryWriter(data, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("mail-attachment-v1");
            writer.Write(attachment.MessagePath);
            writer.Write(attachment.MessageSha256);
            writer.Write(attachment.PartIndex);
            writer.Write(attachment.Name);
            writer.Write(attachment.DecodedSize);
        }
        return Convert.ToHexString(SHA256.HashData(data.GetBuffer().AsSpan(0, checked((int)data.Length))));
    }

    public static MailAttachmentReference CopyResult(ResultItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var attachment = Copy(item.MailAttachment ?? throw new ArgumentException("邮件附件信息缺失。", nameof(item)));
        _ = Describe(attachment);
        if (item.LegacyMailName)
        {
            var separator = Math.Max(attachment.Name.LastIndexOf('/'), attachment.Name.LastIndexOf('\\'));
            var oldName = attachment.Name[(separator + 1)..];
            if (!IsMailboxPath(attachment.MessagePath) || oldName != " " + Describe(attachment).Name)
                throw new ArgumentException("旧邮件名称身份无效。", nameof(item));
        }
        if (item.IsDirectory || item.ArchiveMember is not null || item.DeferredSearch is not null || item.Recheck is not null ||
            !string.Equals(item.Path, attachment.MessagePath, StringComparison.Ordinal) || item.Size != attachment.DecodedSize ||
            item.Id != ResultId(attachment)) throw new ArgumentException("邮件附件记录与来源不一致。", nameof(item));
        return attachment;
    }

    private static string MailboxLabel(int part) => "第 " + (part / MaximumParts + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " 封邮件";

    private static string PstMailboxLabel(MailAttachmentReference value)
    {
        var label = MailboxLabel(value.PartIndex); var prefix = label + " / NID ";
        var end = value.Name.StartsWith(prefix, StringComparison.Ordinal)
            ? value.Name.IndexOf(" / ", prefix.Length, StringComparison.Ordinal) : -1;
        if (!value.Name.StartsWith(prefix, StringComparison.Ordinal) || end <= prefix.Length || end - prefix.Length > 8)
            throw new ArgumentException("PST 附件的邮件节点无法确认，请重新扫描。");
        var node = value.Name[prefix.Length..end]; var file = value.Name[(end + 3)..];
        if (node[0] == '0' || node.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) ||
            string.IsNullOrWhiteSpace(file) || file is "." or ".." || file.IndexOfAny(['/', '\\']) >= 0 ||
            file.Any(c => c < 32 || c == 127))
            throw new ArgumentException("PST 附件的节点或文件名无效，请重新扫描。");
        return label + @"\NID " + node;
    }

    // This is a display and matching label, never a path to open on disk.
    public static (string Name, string Folder, string FullPath) Describe(MailAttachmentReference value)
    {
        var attachment = Copy(value);
        // The mailbox prefix uses a spaced display delimiter, not part of the
        // attachment filename. Preserve genuine leading spaces in that filename.
        var displayName = IsPstPath(attachment.MessagePath)
            ? attachment.Name[(attachment.Name.LastIndexOf(" / ", StringComparison.Ordinal) + 3)..]
            : IsMailboxPath(attachment.MessagePath)
                ? attachment.Name[(MailboxLabel(attachment.PartIndex).Length + 3)..]
                : attachment.Name;
        var separator = Math.Max(displayName.LastIndexOf('/'), displayName.LastIndexOf('\\'));
        var name = displayName[(separator + 1)..];
        if (name.Length == 0) throw new ArgumentException("邮件附件名称无法确认，请重新扫描。", nameof(value));
        var folder = IsPstPath(attachment.MessagePath) ? attachment.MessagePath + "\\" + PstMailboxLabel(attachment) :
            IsMailboxPath(attachment.MessagePath) ? attachment.MessagePath + "\\" + MailboxLabel(attachment.PartIndex) : attachment.MessagePath;
        return (name, folder, folder + "\\" + name);
    }
}
