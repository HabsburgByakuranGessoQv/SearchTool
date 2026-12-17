using System.Runtime.CompilerServices;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    public ResultScopeProgress BeginResultScope(BeginResultScopeCommand command, CancellationToken cancellationToken = default)
    {
        EnterShortWrite(cancellationToken);
        try
        {
            lock (gate) EnsureAccepting();
            cancellationToken.ThrowIfCancellationRequested();
            return ScopeStore().BeginResultScope(command, cancellationToken);
        }
        finally { writerAdmission.Release(); }
    }
    public ResultScopeProgress AppendResultScope(AppendResultScopeCommand command, CancellationToken cancellationToken = default)
    {
        EnterShortWrite(cancellationToken);
        try
        {
            lock (gate) EnsureAccepting();
            cancellationToken.ThrowIfCancellationRequested();
            return ScopeStore().AppendResultScope(command, cancellationToken);
        }
        finally { writerAdmission.Release(); }
    }
    public ResultScopeReference SealResultScope(SealResultScopeCommand command, CancellationToken cancellationToken = default)
    {
        EnterShortWrite(cancellationToken);
        try
        {
            lock (gate) EnsureAccepting();
            cancellationToken.ThrowIfCancellationRequested();
            return ScopeStore().SealResultScope(command, cancellationToken);
        }
        finally { writerAdmission.Release(); }
    }

    private IResultScopeStore ScopeStore() => store as IResultScopeStore ??
        throw new NotSupportedException("当前任务存储不支持在结果中查找。");

    private void ValidateResultScope(ScanRequest request, CancellationToken token = default)
    {
        if (request.ResultScope is not { } scope) return;
        if (request.Roots.Length != 0)
            throw new ArgumentException("结果范围不能与文件或文件夹位置同时使用。");
        if (discovery is not IResultMemberDiscovery)
            throw new NotSupportedException("当前查找组件不支持此结果范围。");
        var expected = ResultScopeContract.CopyReference(scope);
        if (ScopeStore().GetResultScope(expected.Id, token) != expected)
            throw new InvalidDataException("结果范围已变化或不完整，请重新选择。");
    }

    private async IAsyncEnumerable<DiscoveredResource> EnumerateSourceAsync(Run run,
        [EnumeratorCancellation] CancellationToken token)
    {
        if (run.Info.Request.ResultScope is not { } scope)
        {
            var candidates = run.Info.Request.SearchMailAttachments
                ? ((IMailFileDiscovery)discovery).EnumerateWithMailAsync(run.Info.Request, token)
                : run.Info.Request.SearchArchives
                ? ((IArchiveFileDiscovery)discovery).EnumerateWithArchivesAsync(run.Info.Request, token)
                : discovery.EnumerateAsync(run.Info.Request, token);
            await foreach (var resource in candidates.ConfigureAwait(false))
                if (AcceptDiscoveredPath(run, resource)) yield return resource;
            yield break;
        }
        ValidateResultScope(run.Info.Request, token);
        var scopes = ScopeStore();
        var exact = (IResultMemberDiscovery)discovery;
        long cursor = -1, received = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var page = scopes.ReadResultScopePage(scope.Id, cursor, ResultScopeContract.BatchSize, token);
            token.ThrowIfCancellationRequested();
            if (page.Items.Length > ResultScopeContract.BatchSize || page.NextCursor is { } next && next <= cursor)
                throw new InvalidDataException("结果范围分页无效，已停止本次查找。");
            received = checked(received + page.Items.Length);
            if (received > scope.Count) throw new InvalidDataException("结果范围成员数量已变化。");
            // The store has closed its reader/transaction before any path or source work starts.
            var archiveCandidates = new List<DiscoveredResource>();
            var mailCandidates = new List<DiscoveredResource>();
            var allowedMail = page.Items.Where(item => item.MailAttachment is not null).Select(item => item.MailAttachment!).ToHashSet();
            var allowedMembers = page.Items.Where(item => item.ArchiveMember is not null)
                .Select(item => item.ArchiveMember!).ToHashSet();
            await foreach (var resource in exact.EnumerateMembersAsync(run.Info.Request, page.Items, token).ConfigureAwait(false))
            {
                if (!AcceptDiscoveredPath(run, resource)) continue;
                if (resource.ArchiveBatch is not null || resource.MailBatch is not null || resource.ArchiveCandidate || resource.MailCandidate)
                    throw new InvalidDataException("结果范围不能扩大为压缩包或成员批次。");
                if (resource.MailAttachment is { } mail)
                {
                    if (resource.ArchiveMember is not null || !allowedMail.Remove(mail) || resource.Path != mail.MessagePath ||
                        resource.Size != mail.DecodedSize || resource.IsDirectory)
                        throw new InvalidDataException("结果范围的邮件附件无法确认。");
                    if (resource.Excluded || resource.Error is not null) yield return resource;
                    else mailCandidates.Add(resource);
                    continue;
                }
                if (resource.ArchiveMember is not { } archive) { yield return resource; continue; }
                if (!allowedMembers.Remove(archive) || resource.Path != archive.ContainerPath || resource.Size != archive.UncompressedSize ||
                    resource.IsDirectory || resource.ArchiveCandidate)
                    throw new InvalidDataException("结果范围的压缩包成员无法确认。");
                if (resource.Excluded || resource.Error is not null) yield return resource;
                else archiveCandidates.Add(resource);
            }
            foreach (var group in archiveCandidates.GroupBy(resource =>
                (resource.ArchiveMember!.ContainerPath, resource.ArchiveMember.ContainerSha256, resource.ArchiveMember.Route)))
            {
                var resolved = await ResolveScopedArchiveMembersAsync(run, group.ToArray(), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                foreach (var resource in PackScopedArchiveMembers(resolved))
                {
                    token.ThrowIfCancellationRequested();
                    yield return resource;
                }
            }
            foreach (var group in mailCandidates.GroupBy(resource =>
                (resource.MailAttachment!.MessagePath, resource.MailAttachment.MessageSha256)))
            {
                var resolved = await ResolveScopedMailMembersAsync(run, group.ToArray(), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                foreach (var resource in PackScopedMailMembers(resolved))
                {
                    token.ThrowIfCancellationRequested();
                    yield return resource;
                }
            }
            if (page.NextCursor is not { } following) break;
            if (page.Items.Length == 0) throw new InvalidDataException("结果范围分页不完整。");
            cursor = following;
        }
        if (received != scope.Count) throw new InvalidDataException("结果范围的原记录缺失，已保留当前结果。");
    }

    private static IEnumerable<DiscoveredResource> PackScopedMailMembers(DiscoveredResource[] members)
    {
        var pending = new List<DiscoveredResource>(ScopedMailBatch.MaximumMembers);
        long bytes = 0;
        foreach (var candidate in members)
        {
            if (candidate.Error is not null || candidate.Excluded || candidate.Size > ScopedMailBatch.MaximumBytes)
            {
                if (pending.Count != 0) { yield return Pack(); pending.Clear(); bytes = 0; }
                yield return candidate;
                continue;
            }
            if (pending.Count == ScopedMailBatch.MaximumMembers || candidate.Size > ScopedMailBatch.MaximumBytes - bytes)
            { yield return Pack(); pending.Clear(); bytes = 0; }
            pending.Add(candidate); bytes += candidate.Size;
        }
        if (pending.Count != 0) yield return Pack();

        DiscoveredResource Pack()
        {
            if (pending.Count == 1) return pending[0];
            var result = new DiscoveredResource(pending[0].Path, bytes, default)
                { MailBatch = pending.Select(item => item.MailAttachment!).ToArray() };
            _ = ScopedMailBatch.Copy(result);
            return result;
        }
    }

    private static IEnumerable<DiscoveredResource> PackScopedArchiveMembers(DiscoveredResource[] members)
    {
        var pending = new List<DiscoveredResource>(ScopedArchiveBatch.MaximumMembers);
        long bytes = 0;
        foreach (var candidate in members)
        {
            if (candidate.Error is not null || candidate.Excluded || candidate.Size > ScopedArchiveBatch.MaximumBytes)
            {
                if (pending.Count != 0) { yield return Pack(); pending.Clear(); bytes = 0; }
                yield return candidate;
                continue;
            }
            if (pending.Count == ScopedArchiveBatch.MaximumMembers || candidate.Size > ScopedArchiveBatch.MaximumBytes - bytes)
            { yield return Pack(); pending.Clear(); bytes = 0; }
            pending.Add(candidate);
            bytes += candidate.Size;
        }
        if (pending.Count != 0) yield return Pack();

        DiscoveredResource Pack()
        {
            if (pending.Count == 1) return pending[0];
            var batch = pending.Select(item => new ScopedArchiveMember(item.ArchiveMember!, item.Modified)
                { CreatedUtc = item.CreatedUtc, AccessedUtc = item.AccessedUtc }).ToArray();
            var result = new DiscoveredResource(pending[0].Path, bytes, default, ArchiveBatch: batch);
            _ = ScopedArchiveBatch.Copy(result);
            return result;
        }
    }

    private async Task<DiscoveredResource[]> ResolveScopedArchiveMembersAsync(Run run, DiscoveredResource[] candidates, CancellationToken token)
    {
        if (reader is not IArchiveContentReader archives) throw new NotSupportedException("当前读取组件暂不支持压缩包内文件。");
        var first = candidates[0].ArchiveMember!;
        ArchiveContentInventory inventory;
        try { inventory = await archives.InspectArchiveForMemberAsync(first.ContainerPath, 100000, 4L * 1024 * 1024 * 1024, first.Route, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is InvalidDataException || IsFileFailure(error))
        {
            if (token.IsCancellationRequested && LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
                throw new OperationCanceledException("停止时清理状态无法确认。", error, token);
            token.ThrowIfCancellationRequested();
            var reason = LegacySnapshotCleanup.AddToFailureReason(
                error is InvalidDataException ? "压缩包内容清单无法确认，请重新扫描。" : FailureMessage(error), error);
            return candidates.Select(candidate => candidate with { Error = reason }).ToArray();
        }
        token.ThrowIfCancellationRequested();
        if (inventory is null || inventory.Entries is null || inventory.Entries.Length > 100000)
            return candidates.Select(candidate => candidate with { Error = "压缩包内容清单无法确认，请重新扫描。" }).ToArray();
        if (inventory.Route != first.Route || inventory.ContainerPath != first.ContainerPath || !string.Equals(inventory.ContainerSha256, first.ContainerSha256, StringComparison.OrdinalIgnoreCase))
            return candidates.Select(candidate => candidate with { Error = "压缩包已变化，请重新扫描。" }).ToArray();
        var entries = ArchiveInventoryEntries.Freeze(inventory.Entries, token);
        if (entries is null)
            return candidates.Select(candidate => candidate with { Error = "压缩包内容清单无法确认，请重新扫描。" }).ToArray();
        var filter = new ArchiveEntryFilter(run.Info.Request);
        var selected = new List<DiscoveredResource>(candidates.Length);
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            var member = candidate.ArchiveMember!;
            if (member.EntryIndex >= entries.Length || entries[member.EntryIndex] is not { } entry ||
                entry.Index != member.EntryIndex || entry.Name != member.EntryName || entry.Size != member.UncompressedSize || entry.IsDirectory)
            { selected.Add(candidate with { Error = "压缩包内原项目无法确认，请重新扫描。" }); continue; }
            var selection = filter.Select(member.ContainerPath, entry, token);
            if (selection.Decision == ArchiveEntryDecision.Exclude) continue;
            var nameOnly = selection.BodyUnavailable && TryArchiveNameOnly(run, member, entry.ModifiedUtc ?? default, out _);
            selected.Add(candidate with { Modified = entry.ModifiedUtc ?? default, CreatedUtc = entry.CreatedUtc, AccessedUtc = entry.AccessedUtc,
                Error = selection.Decision == ArchiveEntryDecision.NeedsReview && !nameOnly ? selection.Reason ?? "压缩包内项目尚无法确认。" : null });
        }
        return selected.ToArray();
    }

    private sealed class UnrepresentableScanPathException : Exception;

    private bool AcceptDiscoveredPath(Run run, DiscoveredResource resource)
    {
        if (!resource.IsDirectory && LineEvidenceScratch.IsOwned(resource.Path)) return false;
        if (PreviewLayoutContract.WellFormed(resource.Path)) return true;
        lock (gate) run.UnrepresentablePaths = true;
        return false;
    }
}
