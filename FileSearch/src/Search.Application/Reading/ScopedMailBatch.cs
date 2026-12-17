using Search.Contracts;

namespace Search.Application;

internal static class ScopedMailBatch
{
    internal const int MaximumMembers = 32;
    internal const long MaximumBytes = 128L * 1024 * 1024;

    internal static MailAttachmentReference[] Copy(DiscoveredResource resource)
    {
        if (resource.MailBatch is not { Length: >= 2 and <= MaximumMembers } batch || resource.IsDirectory ||
            resource.MailCandidate || resource.MailAttachment is not null || resource.ArchiveCandidate ||
            resource.ArchiveMember is not null || resource.ArchiveBatch is not null || resource.Excluded || resource.Error is not null)
            throw new ArgumentException("邮件附件批次无效。");
        var seen = new HashSet<int>();
        var copy = new MailAttachmentReference[batch.Length];
        string? hash = null; long total = 0;
        for (var index = 0; index < batch.Length; index++)
        {
            var member = MailAttachmentContract.Copy(batch[index]);
            hash ??= member.MessageSha256;
            if (member.MessagePath != resource.Path || member.MessageSha256 != hash || !seen.Add(member.PartIndex) ||
                member.DecodedSize > MaximumBytes - total) throw new ArgumentException("邮件附件批次来源不一致。");
            total += member.DecodedSize;
            copy[index] = member;
        }
        if (resource.Size != total) throw new ArgumentException("邮件附件批次大小不一致。");
        return copy;
    }
}
