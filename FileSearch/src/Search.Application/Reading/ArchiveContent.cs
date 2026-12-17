using Search.Contracts;

namespace Search.Application;

// Archive names are labels, never paths to open on the host filesystem.
public sealed record ArchiveEntryInfo(int Index, string Name, long Size, long CompressedSize,
    bool IsDirectory, bool IsLink, bool IsEncrypted, bool NameUncertain)
{
    public DateTimeOffset? ModifiedUtc { get; init; }
    public DateTimeOffset? CreatedUtc { get; init; }
    public DateTimeOffset? AccessedUtc { get; init; }
    public FileAttributes? DosAttributes { get; init; }
}

public sealed record ArchiveContentInventory(string ContainerPath, string ContainerSha256,
    ArchiveEntryInfo[] Entries, bool Partial)
{
    public ArchiveMemberRoute? Route { get; init; }
}

internal static class ArchiveInventoryEntries
{
    internal static ArchiveEntryInfo[]? Freeze(ArchiveEntryInfo[]? source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source is null || source.Length > 100000) return null;
        var entries = source.ToArray();
        var nameCharacters = 0;
        for (var index = 0; index < entries.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[index];
            if (entry is null || entry.Index != index || string.IsNullOrEmpty(entry.Name) || entry.Name.Length > 32767 ||
                entry.Name.Contains('\0') || !PreviewLayoutContract.WellFormed(entry.Name) ||
                entry.Name.Contains('\ufffd') && !entry.NameUncertain || entry.Size < -1 || entry.CompressedSize < -1 ||
                entry.Name.Length > 1000000 - nameCharacters) return null;
            nameCharacters += entry.Name.Length;
        }
        return entries;
    }
}

// This internal evidence is emitted only after the source and the complete inventory have been rechecked.
public sealed record ArchiveRecoveryProof(string ContainerPath, string ContainerSha256)
{
    public ArchiveMemberRoute? Route { get; init; }
}
internal sealed record ArchiveScanBatch(ResultItem[] Items, ArchiveRecoveryProof? Proof = null);

public sealed record ScopedArchiveMember(ArchiveMemberReference Member, DateTimeOffset Modified)
{
    public DateTimeOffset? CreatedUtc { get; init; }
    public DateTimeOffset? AccessedUtc { get; init; }
}

internal static class ScopedArchiveBatch
{
    internal const int MaximumMembers = 32;
    internal const long MaximumBytes = 1024L * 1024 * 1024;

    internal static ScopedArchiveMember[] Copy(DiscoveredResource resource)
    {
        if (resource.ArchiveBatch is not { Length: >= 2 and <= MaximumMembers } batch || resource.IsDirectory ||
            resource.ArchiveCandidate || resource.MailCandidate || resource.MailAttachment is not null || resource.MailBatch is not null || resource.ArchiveMember is not null || resource.Excluded || resource.Error is not null)
            throw new ArgumentException("压缩包成员批次无效。");
        var copy = new ScopedArchiveMember[batch.Length];
        var seen = new HashSet<int>();
        long total = 0;
        string? hash = null;
        for (var index = 0; index < batch.Length; index++)
        {
            var original = batch[index] ?? throw new ArgumentException("压缩包成员批次无效。");
            var member = ArchiveMemberContract.Copy(original.Member);
            hash ??= member.ContainerSha256;
            if (member.ContainerPath != resource.Path || member.ContainerSha256 != hash ||
                index > 0 && member.Route != copy[0].Member.Route || !seen.Add(member.EntryIndex) ||
                member.UncompressedSize > MaximumBytes - total) throw new ArgumentException("压缩包成员批次来源不一致。");
            total += member.UncompressedSize;
            copy[index] = new(member, original.Modified) { CreatedUtc = original.CreatedUtc, AccessedUtc = original.AccessedUtc };
        }
        if (resource.Size != total) throw new ArgumentException("压缩包成员批次大小不一致。");
        return copy;
    }
}

public interface IArchiveRecoveryStore
{
    BatchCommitReceipt CompleteArchiveRecovery(string jobId, ArchiveRecoveryProof proof);
}

public enum ArchiveMemberFailure
{
    Unsupported,
    LimitReached,
    Corrupt,
    ReadFailed
}

public sealed record ArchiveMemberOutcome<T>(ArchiveMemberReference Member, T? Value, ArchiveMemberFailure? Failure);

// Consumers must keep returned facts private until the entire call succeeds and the source is confirmed.
public interface IArchiveContentReader
{
    Task<ArchiveContentInventory> InspectArchiveAsync(string path, int maximumEntries, long maximumArchiveBytes,
        CancellationToken cancellationToken);

    Task<ArchiveContentInventory> InspectArchiveForMemberAsync(string path, int maximumEntries, long maximumArchiveBytes,
        ArchiveMemberRoute? route, CancellationToken cancellationToken)
    {
        if (route is not null) throw new NotSupportedException("当前读取组件暂不支持此压缩包路线。");
        return InspectArchiveAsync(path, maximumEntries, maximumArchiveBytes, cancellationToken);
    }

    Task<PreviewResponse> PreviewArchiveMemberAsync(ResultItem item, PreviewRequest request, TextReadOptions options,
        CancellationToken cancellationToken);

    Task<PreviewFindResponse> FindArchiveMemberAsync(ResultItem item, PreviewFindRequest request, ScanRequest frozen,
        CancellationToken cancellationToken);

    Task<ArchiveMemberOutcome<T>[]> ReadArchiveMembersAsync<T>(IReadOnlyList<ArchiveMemberReference> members,
        long maximumArchiveBytes, long maximumMemberBytes, long maximumTotalBytes,
        Func<ArchiveMemberReference, Stream, CancellationToken, Task<T>> consume, CancellationToken cancellationToken);

    Task<ArchiveMemberOutcome<T>[]> ReadArchiveMemberContentAsync<T>(IReadOnlyList<ArchiveMemberReference> members,
        long maximumArchiveBytes, long maximumMemberBytes, long maximumTotalBytes, TextReadOptions options,
        Func<ArchiveMemberReference, ContentReadSession, CancellationToken, Task<T>> consume, CancellationToken cancellationToken);
}

internal readonly record struct ArchiveMemberLabels(string Name, string FullName, string Folder)
{
    internal static ArchiveMemberLabels From(ArchiveMemberReference reference)
    {
        var labels = ArchiveMemberContract.Describe(reference);
        return new(labels.Name, labels.FullPath, labels.Folder);
    }
}
