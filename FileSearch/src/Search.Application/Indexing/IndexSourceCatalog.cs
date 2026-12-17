using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using Search.Contracts;

namespace Search.Application.Indexing;

internal enum IndexBodyCoverage { Complete, Partial, NamesOnly, Unavailable }

internal sealed class IndexSourceEntry
{
    private IndexSourceEntry(string entryId, string path, long? size, DateTimeOffset? modifiedUtc,
        ArchiveMemberReference? archive, MailAttachmentReference? attachment, string? sourceHash, string? readerIdentity,
        IndexBodyCoverage coverage, string? notice, bool sourceConfirmed, IndexTextProjection? body)
    {
        EntryId = entryId; Path = path; Size = size; ModifiedUtc = modifiedUtc;
        Archive = archive; Attachment = attachment; SourceHash = sourceHash; ReaderIdentity = readerIdentity;
        Coverage = coverage; Notice = notice; SourceConfirmed = sourceConfirmed; Body = body;
        SourceKey = Key(path, archive, attachment);
        AccountedBytes = 512L + 2L * (entryId.Length + path.Length + SourceKey.Length + (notice?.Length ?? 0) +
            (sourceHash?.Length ?? 0) + (readerIdentity?.Length ?? 0) + (archive?.ContainerPath.Length ?? 0) +
            (archive?.EntryName.Length ?? 0) + (attachment?.MessagePath.Length ?? 0) + (attachment?.Name.Length ?? 0));
    }
    internal string EntryId { get; }
    internal string Path { get; }
    internal long? Size { get; }
    internal DateTimeOffset? ModifiedUtc { get; }
    internal ArchiveMemberReference? Archive { get; }
    internal MailAttachmentReference? Attachment { get; }
    internal string SourceKey { get; }
    internal string? SourceHash { get; }
    internal string? ReaderIdentity { get; }
    internal IndexBodyCoverage Coverage { get; }
    internal string? Notice { get; }
    internal bool SourceConfirmed { get; }
    internal IndexTextProjection? Body { get; }
    internal long AccountedBytes { get; }

    internal static IndexSourceEntry Create(string entryId, string path, long? size, DateTimeOffset? modifiedUtc,
        IndexBodyCoverage coverage, string? notice, bool sourceConfirmed, string? sourceHash = null,
        string? readerIdentity = null, IndexTextProjection? body = null,
        ArchiveMemberReference? archive = null, MailAttachmentReference? attachment = null)
    {
        BodyIndexDefinitionContract.PathText(path);
        if (!BodyIndexDefinitionContract.Id(entryId) || size is < 0 || !Enum.IsDefined(coverage) ||
            archive is not null && attachment is not null ||
            sourceHash is not null && !Hash(sourceHash) || readerIdentity is not null && !Hash(readerIdentity) ||
            notice is not null && (notice.Length is 0 or > 4096 || !PreviewLayoutContract.WellFormed(notice))) throw Invalid();
        archive = archive is null ? null : ArchiveMemberContract.Copy(archive);
        attachment = attachment is null ? null : MailAttachmentContract.Copy(attachment);
        if (archive is not null && (path != archive.ContainerPath || size != archive.UncompressedSize) ||
            attachment is not null && (path != attachment.MessagePath || size != attachment.DecodedSize)) throw Invalid();
        if (archive is not null && ArchiveMemberContract.Describe(archive).Name.Length == 0) throw Invalid();
        if (attachment is not null) _ = MailAttachmentContract.Describe(attachment);
        if (coverage == IndexBodyCoverage.Complete)
        {
            if (!sourceConfirmed || sourceHash is null || readerIdentity is null || size is null ||
                body is not { State: IndexTextReadState.Complete }) throw Invalid();
        }
        else if (body is not null || string.IsNullOrWhiteSpace(notice)) throw Invalid();
        return new(entryId, path, size, modifiedUtc?.ToUniversalTime(), archive, attachment,
            sourceHash, readerIdentity, coverage, notice, sourceConfirmed, body);
    }

    internal IndexEntryTerms CandidateTerms() => new(EntryId, Body, Coverage == IndexBodyCoverage.Complete && SourceConfirmed);
    private static bool Hash(string value) => value.Length == 64 && value.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F');

    internal static string KeyFor(DiscoveredResource source)
    {
        BodyIndexDefinitionContract.PathText(source.Path);
        var archive = source.ArchiveMember is null ? null : ArchiveMemberContract.Copy(source.ArchiveMember);
        var attachment = source.MailAttachment is null ? null : MailAttachmentContract.Copy(source.MailAttachment);
        if (archive is not null && attachment is not null ||
            archive is not null && (archive.ContainerPath != source.Path || archive.UncompressedSize != source.Size) ||
            attachment is not null && (attachment.MessagePath != source.Path || attachment.DecodedSize != source.Size))
            throw Invalid();
        return Key(source.Path, archive, attachment);
    }
    // Ordinary files need exact, case-sensitive path equality, not a newly
    // allocated SHA-256 identity for every discovered file. Container members
    // keep the full existing versioned identity and validation.
    internal static (bool Member, string Key) LookupFor(DiscoveredResource source)
    {
        if (source.ArchiveMember is not null || source.MailAttachment is not null)
            return (true, KeyFor(source));
        BodyIndexDefinitionContract.PathText(source.Path);
        return (false, source.Path);
    }
    private static string Key(string path, ArchiveMemberReference? archive, MailAttachmentReference? attachment)
    {
        using var data = new MemoryStream();
        using (var writer = new BinaryWriter(data, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("FileSearch.IndexSource.v1"); writer.Write(path);
            writer.Write(archive is { Route: not null } ? 3 : archive is not null ? 1 : attachment is not null ? 2 : 0);
            if (archive is not null)
            {
                writer.Write(archive.ContainerSha256); writer.Write(archive.EntryIndex);
                writer.Write(archive.EntryName); writer.Write(archive.UncompressedSize);
            }
            if (attachment is not null)
            {
                writer.Write(attachment.MessageSha256); writer.Write(attachment.PartIndex);
                writer.Write(attachment.Name); writer.Write(attachment.DecodedSize);
            }
        }
        return Convert.ToHexString(SHA256.HashData(data.GetBuffer().AsSpan(0, checked((int)data.Length))));
    }
    private static ArgumentException Invalid() => new("索引来源记录无效或无法确认覆盖范围。");
}

internal sealed class IndexSourceCatalog
{
    private readonly ReadOnlyCollection<IndexSourceEntry> entries;
    private readonly Dictionary<string, IndexSourceEntry> byId;
    private readonly Dictionary<(bool Member, string Key), int> ordinals;
    private IndexSourceCatalog(IndexSourceEntry[] entries, Dictionary<string, IndexSourceEntry> byId,
        Dictionary<(bool Member, string Key), int> ordinals, long bytes)
    { this.entries = Array.AsReadOnly(entries); this.byId = byId; this.ordinals = ordinals; AccountedBytes = bytes; }
    internal ReadOnlyCollection<IndexSourceEntry> Entries => entries;
    internal long AccountedBytes { get; }
    internal IndexSourceEntry? Find(string entryId) => byId.GetValueOrDefault(entryId);
    internal bool TryFindOrdinal((bool Member, string Key) lookup, out int ordinal) =>
        ordinals.TryGetValue(lookup, out ordinal);

    internal static IndexSourceCatalog Create(IEnumerable<IndexSourceEntry> source, CancellationToken token,
        int maximumEntries = 100000, long maximumBytes = 64L * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (maximumEntries is < 1 or > 1000000 || maximumBytes is < 1 or > 256L * 1024 * 1024)
            throw new ArgumentException("索引来源目录预算无效。");
        var rows = new List<IndexSourceEntry>();
        var byId = new Dictionary<string, IndexSourceEntry>(StringComparer.Ordinal);
        var sourceKeys = new HashSet<string>(StringComparer.Ordinal);
        var ordinals = new Dictionary<(bool Member, string Key), int>();
        var parentVersions = new Dictionary<string, string>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var row in source)
        {
            token.ThrowIfCancellationRequested();
            if (row is null || !byId.TryAdd(row.EntryId, row) || !sourceKeys.Add(row.SourceKey))
                throw new ArgumentException("索引来源身份重复。");
            var parent = row.Archive?.ContainerSha256 ?? row.Attachment?.MessageSha256;
            if (!ordinals.TryAdd(parent is null ? (false, row.Path) : (true, row.SourceKey), rows.Count))
                throw new ArgumentException("索引来源身份重复。");
            if (parent is not null)
            {
                if (parentVersions.TryGetValue(row.Path, out var previous) && previous != parent)
                    throw new IOException("同一索引代次中的容器来源版本不一致，不能发布。");
                parentVersions[row.Path] = parent;
            }
            // Include retained projection storage as well as metadata. A source
            // catalog and candidate table have separate explicitly bounded budgets.
            var charge = checked(row.AccountedBytes + (row.Body?.AccountedBytes ?? 0));
            if (rows.Count >= maximumEntries || charge > maximumBytes - bytes)
                throw new IOException("索引来源目录超过本次预算，不能发布不完整代次。");
            bytes += charge; rows.Add(row);
        }
        token.ThrowIfCancellationRequested();
        return new(rows.ToArray(), byId, ordinals, bytes);
    }

    internal IndexCandidateTable BuildCandidates(IndexCandidateBudget budget, CancellationToken token) =>
        IndexCandidateTable.Build(entries.Select(entry => entry.CandidateTerms()), budget, token);
}

