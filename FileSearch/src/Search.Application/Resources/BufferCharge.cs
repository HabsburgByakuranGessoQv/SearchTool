using Search.Contracts;

namespace Search.Application;

/// <summary>Conservative UTF-16/object allowances; shared references count again. Not measured RAM.</summary>
internal static class BufferCharge
{
    internal static long Discovered(DiscoveredResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var total = checked(240 + Text(resource.Path) + Text(resource.Error));
        if (resource.ArchiveMember is { } member)
            total = checked(total + 128 + Text(member.ContainerPath) + Text(member.ContainerSha256) + Text(member.EntryName));
        if (resource.MailAttachment is { } mail)
            total = checked(total + 128 + Text(mail.MessagePath) + Text(mail.MessageSha256) + Text(mail.Name));
        if (resource.MailBatch is { } mailBatch)
        {
            total = checked(total + Array(mailBatch));
            foreach (var batchMail in mailBatch)
                if (batchMail is not null) total = checked(total + 128 + Text(batchMail.MessagePath) + Text(batchMail.MessageSha256) + Text(batchMail.Name));
        }
        if (resource.ArchiveBatch is { } batch)
        {
            total = checked(total + Array(batch));
            foreach (var item in batch)
                if (item?.Member is { } batchMember)
                    total = checked(total + 208 + Text(batchMember.ContainerPath) + Text(batchMember.ContainerSha256) + Text(batchMember.EntryName));
        }
        return total;
    }

    internal static long Result(ResultItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var total = checked(560 + Text(item.Id) + Text(item.JobId) + Text(item.Path) + Text(item.Reason) +
            Text(item.Provider) + Text(item.SourceHash) + Text(item.ScanLayoutIdentity) + Array(item.Locations) + Array(item.RuleResults) + Array(item.FileHashes));
        if (item.JointContentRejection is not null) total = checked(total + 4L * JointContentRejectionCodec.MaximumBytes);
        if (item.SelectedContentSource is { } selected)
            total = checked(total + 64 + Text(selected.Route) + Text(selected.SourceHash) + Text(selected.LayoutIdentity));
        if (item.SelectedContentSource?.Filter is not null || item.SelectedContentSource?.Converter is not null)
            total = checked(total + 4L * SelectedContentSourceCodec.MaximumBytes);
        if (item.ArchiveMember is { } archive)
            total = checked(total + 128 + Text(archive.ContainerPath) + Text(archive.ContainerSha256) + Text(archive.EntryName));
        if (item.MailAttachment is { } mail)
            total = checked(total + 128 + Text(mail.MessagePath) + Text(mail.MessageSha256) + Text(mail.Name));
        if (item.Locations is not null)
            foreach (var hit in item.Locations)
                if (hit is not null) total = checked(total + 96 + Text(hit.Word) + Text(hit.Location) + Strings(hit.RuleIds));
        if (item.RuleResults is not null)
            foreach (var rule in item.RuleResults)
                if (rule is not null) total = checked(total + 96 + Text(rule.RuleId));
        if (item.FileHashes is not null)
            foreach (var hash in item.FileHashes)
                if (hash is not null) total = checked(total + 64 + Text(hash.Value));
        if (item.MetadataMatches is { } metadata)
        {
            total = checked(total + 96 + Array(metadata.Locations));
            if (metadata.Locations is not null)
                foreach (var hit in metadata.Locations)
                    if (hit is not null) total = checked(total + 96 + Text(hit.Word) + Strings(hit.RuleIds));
        }
        if (item.DeferredSearch is { } deferred)
            total = checked(total + 224 + Text(deferred.Source.PrefixSha256) + Text(deferred.Source.Encoding) + Text(deferred.Source.FileIdentity));
        if (item.Recheck is not null) total = checked(total + 96);
        return total;
    }

    private static long Text(string? value) => value is null ? 0 : checked(32 + 2L * value.Length);
    private static long Array<T>(T[]? values) => values is null ? 0 : checked(32 + 8L * values.LongLength);
    private static long Strings(string[]? values)
    {
        var total = Array(values);
        if (values is not null) foreach (var value in values) total = checked(total + Text(value));
        return total;
    }
}
