using System.Threading.Channels;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private async Task ConsumeMailAsync(Run run, DiscoveredResource container, ChannelWriter<BufferedItem<ResultItem>> results)
    {
        MailRecoveryProof? proof = null;
        try
        {
            if (!container.MailCandidate || container.IsDirectory) throw new ArgumentException("邮件候选无效。");
            if (container.Error is not null) throw new IOException(container.Error);
            if (reader is not IMailAttachmentContentReader mailReader) throw new NotSupportedException("当前读取组件暂不支持邮件附件。");
            if (Metadata(container.Path) != (container.Size, container.Modified)) throw new IOException("邮件在等待扫描时发生变化，请重新检查。");
            const long limit = 128L * 1024 * 1024;
            var token = run.Cancellation.Token;
            var inventory = await mailReader.InspectMailAttachmentsAsync(container.Path, limit, limit, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (inventory is null || inventory.MessagePath != container.Path || inventory.Members is null ||
                inventory.Members.Length > MailAttachmentContract.InventoryPartLimit(container.Path) ||
                inventory.MessageSha256 is not { Length: 64 } || inventory.MessageSha256.Any(c => !Uri.IsHexDigit(c)))
                throw new InvalidDataException("邮件附件清单来源无法确认。");
            var filter = new MailAttachmentFilter(run.Info.Request);
            var pending = new List<MailAttachmentReference>();
            var seen = new Dictionary<int, MailAttachmentReference>(); long bytes = 0;
            var unresolved = inventory.Partial;
            var members = new MailAttachmentReference[inventory.Members.Length];
            for (var index = 0; index < inventory.Members.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                MailAttachmentReference member;
                try { member = MailAttachmentContract.Copy(inventory.Members[index]); }
                catch (ArgumentException error) { throw new InvalidDataException("邮件附件清单来源无法确认。", error); }
                if (member.MessagePath != container.Path || !string.Equals(member.MessageSha256, inventory.MessageSha256, StringComparison.OrdinalIgnoreCase) ||
                    !seen.TryAdd(member.PartIndex, member)) throw new InvalidDataException("邮件附件清单来源无法确认。");
                members[index] = member;
            }
            foreach (var member in members)
            {
                token.ThrowIfCancellationRequested();
                var selected = filter.Select(member, token);
                if (selected.Decision == MailAttachmentDecision.Exclude) continue;
                try { _ = MailAttachmentContract.Describe(member); }
                catch (ArgumentException) { unresolved = true; await PublishIssueAsync("邮件附件名称无法确认。").ConfigureAwait(false); continue; }
                if (selected.Decision == MailAttachmentDecision.NeedsReview || member.DecodedSize > limit)
                {
                    unresolved = true;
                    var resource = new DiscoveredResource(member.MessagePath, member.DecodedSize, default);
                    await PublishArchiveResultAsync(run, results, BindMailAttachment(Unknown(run, resource, ReadCoverage.NotScanned, selected.Reason ?? "邮件附件超过本次读取限额。"), member)).ConfigureAwait(false);
                    continue;
                }
                if (pending.Count == 32 || member.DecodedSize > limit - bytes)
                {
                    await PublishBatchAsync().ConfigureAwait(false);
                    pending.Clear(); bytes = 0;
                }
                pending.Add(member); bytes += member.DecodedSize;
            }
            if (pending.Count != 0) await PublishBatchAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (inventory.Partial) await PublishIssueAsync("邮件附件清单不完整，请检查后重试。").ConfigureAwait(false);
            if (!unresolved && run.IsRecoveryRun && store is IMailRecoveryStore)
            {
                var confirmed = await mailReader.InspectMailAttachmentsAsync(container.Path, limit, limit, token).ConfigureAwait(false);
                if (confirmed is null || confirmed.Members is null ||
                    confirmed.Members.Length > MailAttachmentContract.InventoryPartLimit(container.Path) ||
                    confirmed.Partial || confirmed.MessagePath != inventory.MessagePath ||
                    !string.Equals(confirmed.MessageSha256, inventory.MessageSha256, StringComparison.OrdinalIgnoreCase) ||
                    Metadata(container.Path) != (container.Size, container.Modified))
                    throw new IOException("邮件在扫描期间发生变化，请重新检查。");
                if (confirmed.Members.Length != seen.Count) throw new IOException("邮件附件清单无法确认，请重新检查。");
                var checkedParts = new HashSet<int>();
                foreach (var original in confirmed.Members)
                {
                    token.ThrowIfCancellationRequested();
                    MailAttachmentReference member;
                    try { member = MailAttachmentContract.Copy(original); }
                    catch (ArgumentException error) { throw new InvalidDataException("邮件附件清单无法确认，请重新检查。", error); }
                    if (!checkedParts.Add(member.PartIndex) || !seen.TryGetValue(member.PartIndex, out var previous) || previous != member)
                        throw new IOException("邮件附件清单无法确认，请重新检查。");
                }
                token.ThrowIfCancellationRequested();
                proof = new(inventory.MessagePath, inventory.MessageSha256);
            }

            async Task PublishBatchAsync()
            {
                ResultItem[] items;
                try { items = await ReadMailAttachmentBatchAsync(run, pending, token).ConfigureAwait(false); }
                catch (Exception error) when (IsFileFailure(error) && !LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
                {
                    token.ThrowIfCancellationRequested();
                    items = pending.Select(member => BindMailAttachment(Unknown(run,
                        new DiscoveredResource(member.MessagePath, member.DecodedSize, default), ReadCoverage.Unreadable, FailureMessage(error)), member)).ToArray();
                }
                token.ThrowIfCancellationRequested();
                unresolved |= items.Any(item => item.Match == MatchStatus.Undetermined ||
                    item.Coverage is ReadCoverage.Partial or ReadCoverage.Unreadable or ReadCoverage.NotScanned);
                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();
                    await PublishArchiveResultAsync(run, results, item).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException error) when (run.Cancellation.IsCancellationRequested)
        {
            if (InterruptedCleanupReason(error) is { } reason)
                await PublishIssueAsync(reason, ReadCoverage.NotScanned).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidDataException || IsFileFailure(error))
        {
            var cancelled = run.Cancellation.IsCancellationRequested;
            var reason = cancelled ? InterruptedCleanupReason(error) :
                LegacySnapshotCleanup.AddToFailureReason(container.Error ??
                    (error is InvalidDataException ? "邮件附件信息无法确认，请检查后重试。" : FailureMessage(error)), error);
            if (reason is not null) await PublishIssueAsync(reason, cancelled ? ReadCoverage.NotScanned : ReadCoverage.Unreadable).ConfigureAwait(false);
        }
        if (run.Cancellation.IsCancellationRequested) proof = null;
        await PublishArchiveMarkerAsync(run, results, null, mailProof: proof).ConfigureAwait(false);

        Task PublishIssueAsync(string reason, ReadCoverage coverage = ReadCoverage.Unreadable) => PublishArchiveResultAsync(run, results,
            Unknown(run, container, coverage, reason) with { Id = MailAttachmentContract.InventoryIssueId(container.Path) });
    }

    private async Task ConsumeScopedMailBatchAsync(Run run, DiscoveredResource resource, ChannelWriter<BufferedItem<ResultItem>> results)
    {
        var batch = ScopedMailBatch.Copy(resource);
        ResultItem[] items;
        var publishAfterStop = false;
        try
        {
            items = await ReadMailAttachmentBatchAsync(run, batch, run.Cancellation.Token).ConfigureAwait(false);
            run.Cancellation.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException error) when (run.Cancellation.IsCancellationRequested)
        {
            var reason = InterruptedCleanupReason(error);
            publishAfterStop = reason is not null;
            items = reason is null ? [] : FailedMembers(reason, ReadCoverage.NotScanned);
        }
        catch (Exception error) when (error is InvalidDataException || IsFileFailure(error))
        {
            var cancelled = run.Cancellation.IsCancellationRequested;
            var reason = cancelled ? InterruptedCleanupReason(error) : LegacySnapshotCleanup.AddToFailureReason(
                error is InvalidDataException ? "邮件附件信息无法确认，请重新扫描。" : FailureMessage(error), error);
            publishAfterStop = LegacySnapshotCleanup.HasUnconfirmedCleanup(error);
            items = reason is null ? [] : FailedMembers(reason, cancelled ? ReadCoverage.NotScanned : ReadCoverage.Unreadable);
        }
        ResultItem[] FailedMembers(string reason, ReadCoverage coverage) => batch.Select(member => BindMailAttachment(Unknown(run,
            new DiscoveredResource(member.MessagePath, member.DecodedSize, default), coverage,
            publishAfterStop ? "本批项目：" + reason : reason), member)).ToArray();
        var first = true;
        foreach (var item in items)
        {
            if (run.Cancellation.IsCancellationRequested && !publishAfterStop) break;
            await PublishArchiveResultAsync(run, results, item, alreadyCounted: first).ConfigureAwait(false);
            first = false;
        }
        await PublishArchiveMarkerAsync(run, results, null, ignorePassProgress: true).ConfigureAwait(false);
    }

    private async Task<DiscoveredResource[]> ResolveScopedMailMembersAsync(Run run, DiscoveredResource[] candidates, CancellationToken token)
    {
        if (reader is not IMailAttachmentContentReader attachments) throw new NotSupportedException("当前读取组件暂不支持邮件附件。");
        var first = candidates[0].MailAttachment!;
        const long limit = 128L * 1024 * 1024;
        MailAttachmentInventory inventory;
        try { inventory = await attachments.InspectMailAttachmentsAsync(first.MessagePath, limit, limit, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is InvalidDataException || IsFileFailure(error))
        {
            if (token.IsCancellationRequested && LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
                throw new OperationCanceledException("停止时清理状态无法确认。", error, token);
            token.ThrowIfCancellationRequested();
            var reason = LegacySnapshotCleanup.AddToFailureReason(
                error is InvalidDataException ? "邮件附件清单无法确认，请重新扫描。" : FailureMessage(error), error);
            return candidates.Select(candidate => candidate with { Error = reason }).ToArray();
        }
        token.ThrowIfCancellationRequested();
        if (inventory is null)
            return candidates.Select(candidate => candidate with { Error = "邮件附件清单无法确认，请重新扫描。" }).ToArray();
        if (inventory.MessagePath != first.MessagePath || !string.Equals(inventory.MessageSha256, first.MessageSha256, StringComparison.OrdinalIgnoreCase))
            return candidates.Select(candidate => candidate with { Error = "邮件已变化，请重新扫描。" }).ToArray();
        var available = IndexScopedMailMembers(inventory.Members, first.MessagePath, first.MessageSha256, token);
        var filter = new MailAttachmentFilter(run.Info.Request);
        var selected = new List<DiscoveredResource>(candidates.Length);
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            var member = candidate.MailAttachment!;
            if (available is null || !available.Contains(member))
            { selected.Add(candidate with { Error = "原邮件附件无法确认，请重新扫描。" }); continue; }
            var selection = filter.Select(member, token);
            if (selection.Decision == MailAttachmentDecision.Exclude) continue;
            selected.Add(candidate with { Error = selection.Decision == MailAttachmentDecision.NeedsReview ? selection.Reason : null });
        }
        return selected.ToArray();
    }

    internal static HashSet<MailAttachmentReference>? IndexScopedMailMembers(MailAttachmentReference[]? members, string path, string sha256, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (members is null || members.Length > MailAttachmentContract.InventoryPartLimit(path)) return null;
        var seen = new HashSet<int>();
        var result = new HashSet<MailAttachmentReference>();
        foreach (var original in members)
        {
            token.ThrowIfCancellationRequested();
            if (original is null) return null;
            MailAttachmentReference member;
            try { member = MailAttachmentContract.Copy(original); }
            catch (ArgumentException) { return null; }
            if (member.MessagePath != path || !string.Equals(member.MessageSha256, sha256, StringComparison.OrdinalIgnoreCase)) return null;
            if (!seen.Add(member.PartIndex)) return null;
            result.Add(member);
        }
        return result;
    }

    private async Task<ResultItem> ReadScopedMailMemberAsync(Run run, DiscoveredResource resource)
    {
        var member = MailAttachmentContract.Copy(resource.MailAttachment ?? throw new ArgumentException("邮件附件候选无效。"));
        if (resource.Path != member.MessagePath || resource.Size != member.DecodedSize || resource.IsDirectory || resource.MailCandidate ||
            resource.ArchiveMember is not null || resource.ArchiveBatch is not null || resource.ArchiveCandidate || resource.MailBatch is not null)
            throw new ArgumentException("邮件附件候选无效。");
        if (resource.Excluded)
            return BindMailAttachment(Unknown(run, resource, ReadCoverage.Excluded, resource.Error ?? "已按设置排除。", MatchStatus.NotMatched), member);
        if (resource.Error is not null)
            return BindMailAttachment(Unknown(run, resource, resource.FailureKind is null ? ReadCoverage.NotScanned : ReadCoverage.Unreadable, resource.Error), member);
        try { return (await ReadMailAttachmentBatchAsync(run, [member], run.Cancellation.Token).ConfigureAwait(false)).Single(); }
        catch (InvalidDataException error)
        {
            if (run.Cancellation.IsCancellationRequested && LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
                throw new OperationCanceledException("停止时清理状态无法确认。", error, run.Cancellation.Token);
            run.Cancellation.Token.ThrowIfCancellationRequested();
            var reason = LegacySnapshotCleanup.AddToFailureReason("邮件附件信息无法确认，请重新扫描。", error);
            return BindMailAttachment(Unknown(run, resource, ReadCoverage.Unreadable, reason), member);
        }
    }

    // Results stay private until the reader has verified the complete batch and its source.
    private async Task<ResultItem[]> ReadMailAttachmentBatchAsync(Run run, IReadOnlyList<MailAttachmentReference> members,
        CancellationToken token)
    {
        if (reader is not IMailAttachmentContentReader mailReader)
            throw new NotSupportedException("当前读取组件暂不支持邮件附件。");
        const long limit = 128L * 1024 * 1024;
        var expected = members.Select(MailAttachmentContract.Copy).ToArray();
        if (expected.Length == 0 || expected.Select(member => member.PartIndex).Distinct().Count() != expected.Length ||
            expected.Any(member => member.MessagePath != expected[0].MessagePath || member.MessageSha256 != expected[0].MessageSha256))
            throw new ArgumentException("邮件附件批次无效。", nameof(members));
        if (run.HashRules.Length != 0)
            return await ReadMailAttachmentHashesAsync(run, mailReader, expected, token).ConfigureAwait(false);
        var ready = new Dictionary<MailAttachmentReference, ResultItem>();
        var toRead = new List<MailAttachmentReference>();
        foreach (var member in expected)
        {
            token.ThrowIfCancellationRequested();
            var resource = new DiscoveredResource(member.MessagePath, member.DecodedSize, default);
            if (run.Matcher is null)
            {
                ready.Add(member, BindMailAttachment(new ResultItem { JobId = run.Info.Id, Path = resource.Path,
                    Size = resource.Size, Modified = resource.Modified, Match = MatchStatus.Matched,
                    Coverage = ReadCoverage.Complete, MatchCount = 0, Provider = "文件条件" }, member));
                continue;
            }
            var context = run.Matcher.PrepareMailAttachment(member, token);
            if (run.Matcher.NeedsBody(context))
            {
                var indexed = await TryIndexContainerNonMatchAsync(run, resource with { MailAttachment = member }).ConfigureAwait(false);
                if (indexed is not null) ready.Add(member, BindMailAttachment(indexed, member));
                else toRead.Add(member);
                continue;
            }
            ready.Add(member, BindMailAttachment(NameRuleResult(run, resource, (resource.Size, resource.Modified),
                run.Matcher.EvaluateEmpty(context)), member));
        }
        if (toRead.Count == 0) return expected.Select(member => ready[member]).ToArray();
        var results = await mailReader.ReadMailAttachmentContentsAsync(toRead, limit, limit, limit,
            TextReadOptions.From(run.Info.Request), async (member, session, memberToken) =>
            {
                memberToken.ThrowIfCancellationRequested();
                var resource = new DiscoveredResource(member.MessagePath, member.DecodedSize, default);
                ResultItem item;
                try { item = await ReadAsync(run, resource, archiveSession: session, mail: member).ConfigureAwait(false); }
                catch (Exception error) when (IsFileFailure(error) &&
                    !(memberToken.IsCancellationRequested && LegacySnapshotCleanup.HasUnconfirmedCleanup(error)))
                {
                    memberToken.ThrowIfCancellationRequested();
                    item = Unknown(run, resource, ReadCoverage.Unreadable,
                        LegacySnapshotCleanup.AddToFailureReason(FailureMessage(error), error));
                }
                return BindMailAttachment(item, member);
            }, token).ConfigureAwait(false);
        if (results is null || results.Length != toRead.Count) throw new InvalidDataException("邮件附件检查结果不完整。");
        var byMember = ready;
        var allowed = toRead.ToHashSet();
        foreach (var result in results)
            if (result is null || result.Member is null || !allowed.Contains(result.Member) || result.Value is null ||
                result.Value.MailAttachment != result.Member || result.Value.Id != MailAttachmentContract.ResultId(result.Member) ||
                !byMember.TryAdd(result.Member, result.Value))
                throw new InvalidDataException("邮件附件检查结果来源不一致。");
        return expected.Select(member => byMember[member]).ToArray();
    }

    private static ResultItem BindMailAttachment(ResultItem item, MailAttachmentReference reference)
    {
        var member = MailAttachmentContract.Copy(reference);
        return item with { Id = MailAttachmentContract.ResultId(member), Path = member.MessagePath,
            Size = member.DecodedSize, Modified = default, CreatedUtc = null, AccessedUtc = null, MailAttachment = member,
            Provider = item.Provider == FileHashContract.Provider && item.FileHashes is null ? null : item.Provider };
    }
}
