using Search.Application;
using Search.Application.Indexing;
using Search.Contracts;

namespace Search.Infrastructure.Indexing;

// Container names remain labels. The existing reader owns extraction, source
// pinning and cleanup; this module never constructs a disk path from a name.
internal sealed class LocalIndexContainerReader(IArchiveContentReader? archives, IMailAttachmentContentReader? mail,
    Func<string>? readingIdentity = null) : IIndexContainerSourceReader
{
    private const long ArchiveLimit = 4L * 1024 * 1024 * 1024;
    private const long MemberLimit = 1024L * 1024 * 1024;
    private const long MailLimit = 128L * 1024 * 1024;
    private readonly Func<string> identity = readingIdentity ?? LocalIndexSourceReader.ReadingIdentity;
    public bool SupportsArchives => archives is not null;
    public bool SupportsMail => mail is not null;

    public async Task<IndexSourceEntry[]> ReadAsync(DiscoveredResource container, BodyIndexDefinition original,
        IndexTextLimits textLimits, BodyIndexBuildBudget remaining, CancellationToken token)
    {
        var definition = BodyIndexDefinitionContract.Copy(original);
        textLimits.Validate();
        if (remaining.MaximumSources is < 1 or > 100000 || remaining.MaximumSourceBytes is < 1 or > 64L * 1024 * 1024 ||
            container.ArchiveCandidate == container.MailCandidate || container.IsDirectory || container.Excluded ||
            container.Error is not null || container.ArchiveMember is not null || container.ArchiveBatch is not null ||
            container.MailAttachment is not null || container.MailBatch is not null || container.Size < 0)
            throw new ArgumentException("索引容器或剩余预算无效。");
        BodyIndexDefinitionContract.PathText(container.Path);
        token.ThrowIfCancellationRequested();
        var before = identity();
        if (!IndexCommitReceipt.Hash(before)) throw new InvalidDataException("容器索引读取身份无效。");
        var accumulator = new Accumulator(remaining);
        using var captureGate = new SemaphoreSlim(1, 1);
        long provisionalBytes = 0;
        var options = new TextReadOptions(definition.Scope.TextEncoding, definition.Scope.TextLineEndings, definition.Scope.ReadUnknownAsText);
        var request = new ScanRequest { Roots = definition.Scope.Roots, Extensions = definition.Scope.Extensions, Target = SearchTarget.Files };
        if (container.ArchiveCandidate)
        {
            if (!definition.Scope.SearchArchives || archives is null) throw new NotSupportedException("压缩包索引读取组件不可用。");
            var route = definition.Scope.ExpandCompoundTar && ArchiveMemberContract.IsCompoundTarPath(container.Path)
                ? ArchiveMemberRoute.ExpandedCompoundTar : (ArchiveMemberRoute?)null;
            var inventory = await archives.InspectArchiveForMemberAsync(container.Path, 100000, ArchiveLimit, route, token).ConfigureAwait(false);
            if (inventory is null || inventory.Route != route || inventory.ContainerPath != container.Path || inventory.Partial || inventory.Entries is null ||
                inventory.Entries.Length > 100000 || !IndexCommitReceipt.Hash(inventory.ContainerSha256))
                throw new IOException("压缩包成员清单未完整确认，未发布本次索引。");
            inventory = inventory with { Entries = inventory.Entries.Select(entry =>
                entry is null ? throw new InvalidDataException("压缩包清单含空项。") : entry with { }).ToArray() };
            var filter = new ArchiveEntryFilter(request);
            var seen = new HashSet<int>();
            var batch = new List<ArchiveMemberReference>();
            var dates = new Dictionary<ArchiveMemberReference, DateTimeOffset?>();
            long bytes = 0;
            foreach (var entry in inventory.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry is null || !seen.Add(entry.Index)) throw new InvalidDataException("压缩包清单包含重复或无效项。");
                var selection = filter.Select(container.Path, entry, token);
                if (selection.Decision == ArchiveEntryDecision.Exclude) continue;
                if (entry.NameUncertain || entry.Size < 0) throw new IOException("压缩包成员名称或大小无法确认，未发布截断范围。");
                var member = ArchiveMemberContract.Copy(new() { ContainerPath = container.Path, ContainerSha256 = inventory.ContainerSha256,
                    EntryIndex = entry.Index, EntryName = entry.Name, UncompressedSize = entry.Size, Route = inventory.Route });
                if (!definition.Scope.IndexContents)
                {
                    accumulator.Add(Fallback(member, entry.ModifiedUtc, IndexBodyCoverage.NamesOnly, "按设置仅收录文件名，正文未读取。"));
                    continue;
                }
                if (selection.Decision != ArchiveEntryDecision.Include || entry.IsEncrypted || entry.IsLink || entry.Size > MemberLimit)
                {
                    accumulator.Add(Fallback(member, entry.ModifiedUtc, IndexBodyCoverage.Unavailable,
                        selection.Reason ?? "成员受保护或超过读取限制，正文保留直接查找回退。"));
                    continue;
                }
                if (batch.Count == 32 || member.UncompressedSize > MemberLimit - bytes) await Flush();
                batch.Add(member); dates.Add(member, entry.ModifiedUtc); bytes += member.UncompressedSize;
            }
            if (batch.Count != 0) await Flush();
            var confirmed = await archives.InspectArchiveForMemberAsync(container.Path, 100000, ArchiveLimit, inventory.Route, token).ConfigureAwait(false);
            if (confirmed is null || confirmed.Partial || confirmed.Route != inventory.Route || confirmed.ContainerPath != inventory.ContainerPath ||
                confirmed.ContainerSha256 != inventory.ContainerSha256 || confirmed.Entries is null ||
                !confirmed.Entries.SequenceEqual(inventory.Entries))
                throw new IOException("压缩包在索引期间发生变化，未发布本次索引。");

            async Task Flush()
            {
                var expected = batch.ToArray();
                if (expected.Length > remaining.MaximumSources - accumulator.Rows.Count)
                    throw new IOException("容器来源数超过剩余预算，未读取或发布截断范围。");
                provisionalBytes = 0;
                // The callback evidence is provisional. No row is admitted to
                // the generation until the whole reader call has returned.
                var results = await archives.ReadArchiveMemberContentAsync(expected, ArchiveLimit, MemberLimit, MemberLimit, options,
                    async (member, session, cancellation) =>
                    {
                        if (!expected.Contains(member)) throw new InvalidDataException("压缩包回调返回了不同成员。");
                        return await Capture(session, cancellation);
                    }, token).ConfigureAwait(false);
                if (results is null || results.Length != expected.Length) throw new InvalidDataException("压缩包索引读取结果不完整。");
                var allowed = expected.ToHashSet();
                var returned = new HashSet<ArchiveMemberReference>();
                foreach (var result in results)
                {
                    if (result is null || result.Member is null || !allowed.Contains(result.Member) || !returned.Add(result.Member) ||
                        result.Failure is { } failure && !Enum.IsDefined(failure) || result.Failure is not null && result.Value is not null)
                        throw new InvalidDataException("压缩包索引读取结果来源不一致。");
                    var member = result.Member;
                    accumulator.Add(result.Failure is not null
                        ? Fallback(member, dates[member], IndexBodyCoverage.Unavailable, "成员未完整读取，正文保留直接查找回退。")
                        : Row(result.Value ?? throw new InvalidDataException("压缩包索引读取结果为空。"), member.ContainerPath,
                            member.UncompressedSize, dates[member], member, null));
                }
                batch.Clear(); dates.Clear(); bytes = 0;
            }
        }
        else
        {
            if (!definition.Scope.SearchMailAttachments || mail is null) throw new NotSupportedException("邮件附件索引读取组件不可用。");
            var inventory = await mail.InspectMailAttachmentsAsync(container.Path, MailLimit, MailLimit, token).ConfigureAwait(false);
            if (inventory.MessagePath != container.Path || inventory.Partial || inventory.Members is null ||
                inventory.Members.Length > MailAttachmentContract.InventoryPartLimit(container.Path) || !IndexCommitReceipt.Hash(inventory.MessageSha256))
                throw new IOException("邮件附件清单未完整确认，未发布本次索引。");
            inventory = inventory with { Members = inventory.Members.Select(MailAttachmentContract.Copy).ToArray() };
            var filter = new MailAttachmentFilter(request);
            var seen = new HashSet<int>();
            var batch = new List<MailAttachmentReference>(); long bytes = 0;
            foreach (var originalMember in inventory.Members)
            {
                token.ThrowIfCancellationRequested();
                var member = MailAttachmentContract.Copy(originalMember);
                if (member.MessagePath != container.Path || member.MessageSha256 != inventory.MessageSha256 || !seen.Add(member.PartIndex))
                    throw new InvalidDataException("邮件附件清单来源不一致。");
                var selection = filter.Select(member, token);
                if (selection.Decision == MailAttachmentDecision.Exclude) continue;
                if (!definition.Scope.IndexContents)
                {
                    accumulator.Add(MailFallback(member, IndexBodyCoverage.NamesOnly, "按设置仅收录附件名称，正文未读取。"));
                    continue;
                }
                if (selection.Decision != MailAttachmentDecision.Include || member.DecodedSize > MailLimit)
                {
                    accumulator.Add(MailFallback(member, IndexBodyCoverage.Unavailable, selection.Reason ?? "附件超过读取限制，正文保留直接查找回退。"));
                    continue;
                }
                if (batch.Count == 32 || member.DecodedSize > MailLimit - bytes) await Flush();
                batch.Add(member); bytes += member.DecodedSize;
            }
            if (batch.Count != 0) await Flush();
            var confirmed = await mail.InspectMailAttachmentsAsync(container.Path, MailLimit, MailLimit, token).ConfigureAwait(false);
            if (confirmed.Partial || confirmed.MessagePath != inventory.MessagePath || confirmed.MessageSha256 != inventory.MessageSha256 ||
                confirmed.Members is null || !confirmed.Members.SequenceEqual(inventory.Members))
                throw new IOException("邮件在索引期间发生变化，未发布本次索引。");

            async Task Flush()
            {
                var expected = batch.ToArray();
                if (expected.Length > remaining.MaximumSources - accumulator.Rows.Count)
                    throw new IOException("容器来源数超过剩余预算，未读取或发布截断范围。");
                provisionalBytes = 0;
                var results = await mail.ReadMailAttachmentContentsAsync(expected, MailLimit, MailLimit, MailLimit, options,
                    async (member, session, cancellation) =>
                    {
                        if (!expected.Contains(member)) throw new InvalidDataException("邮件回调返回了不同附件。");
                        return await Capture(session, cancellation);
                    }, token).ConfigureAwait(false);
                if (results is null || results.Length != expected.Length) throw new InvalidDataException("邮件索引读取结果不完整。");
                var allowed = expected.ToHashSet(); var returned = new HashSet<MailAttachmentReference>();
                foreach (var result in results)
                {
                    if (result is null || result.Member is null || !allowed.Contains(result.Member) || !returned.Add(result.Member) || result.Value is null)
                        throw new InvalidDataException("邮件索引读取结果来源不一致。");
                    accumulator.Add(Row(result.Value, result.Member.MessagePath, result.Member.DecodedSize, null, null, result.Member));
                }
                batch.Clear(); bytes = 0;
            }
        }
        token.ThrowIfCancellationRequested();
        if (identity() != before) throw new IOException("容器读取环境已变化，未发布本次索引。");
        return accumulator.Rows.ToArray();

        async Task<CaptureResult> Capture(ContentReadSession session, CancellationToken cancellation)
        {
            await captureGate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                var ranges = session.MatchRanges.ToArray();
                var projection = await IndexTextAnalyzer.ReadAsync(session.Reader, ranges, textLimits, cancellation).ConfigureAwait(false);
                var complete = projection.State == IndexTextReadState.Complete && session.Coverage == ReadCoverage.Complete &&
                    session.Provider == "text" && !session.Protected && !session.SourceChangedDuringRead &&
                    LocalIndexSourceReader.EncodingConfirmed(session) &&
                    ranges.SequenceEqual(session.MatchRanges) && session.SourceHash is { } hash && IndexCommitReceipt.Hash(hash);
                if (complete)
                {
                    if (projection.AccountedBytes > accumulator.FreeBytes - provisionalBytes)
                        throw new IOException("容器候选正文超过剩余预算，未保留截断投影。");
                    provisionalBytes += projection.AccountedBytes;
                }
                return new(complete ? projection : null, complete ? session.SourceHash : null, session.Protected);
            }
            finally { captureGate.Release(); }
        }
        IndexSourceEntry Row(CaptureResult capture, string path, long size, DateTimeOffset? modified,
            ArchiveMemberReference? archive, MailAttachmentReference? attachment) => capture.Projection is not null
            ? IndexSourceEntry.Create(Guid.NewGuid().ToString("N"), path, size, modified, IndexBodyCoverage.Complete, null, true,
                capture.Hash, before, capture.Projection, archive, attachment)
            : IndexSourceEntry.Create(Guid.NewGuid().ToString("N"), path, size, modified,
                capture.Protected ? IndexBodyCoverage.Unavailable : IndexBodyCoverage.Partial,
                "正文或读取覆盖未完整确认，保留直接查找回退。", false, archive: archive, attachment: attachment);
    }

    private static IndexSourceEntry Fallback(ArchiveMemberReference member, DateTimeOffset? date, IndexBodyCoverage coverage, string notice) =>
        IndexSourceEntry.Create(Guid.NewGuid().ToString("N"), member.ContainerPath, member.UncompressedSize, date, coverage, notice, false, archive: member);
    private static IndexSourceEntry MailFallback(MailAttachmentReference member, IndexBodyCoverage coverage, string notice) =>
        IndexSourceEntry.Create(Guid.NewGuid().ToString("N"), member.MessagePath, member.DecodedSize, null, coverage, notice, false, attachment: member);
    private sealed record CaptureResult(IndexTextProjection? Projection, string? Hash, bool Protected);
    private sealed class Accumulator(BodyIndexBuildBudget budget)
    {
        internal readonly List<IndexSourceEntry> Rows = [];
        private long bytes;
        internal long FreeBytes => budget.MaximumSourceBytes - bytes;
        internal void Add(IndexSourceEntry row)
        {
            var charge = checked(row.AccountedBytes + (row.Body?.AccountedBytes ?? 0));
            if (Rows.Count >= budget.MaximumSources || charge > budget.MaximumSourceBytes - bytes)
                throw new IOException("容器索引超过本次剩余预算，未发布截断范围。");
            bytes += charge; Rows.Add(row);
        }
    }
}

