using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private async Task ConsumeArchiveAsync(Run run, DiscoveredResource container, ChannelWriter<BufferedItem<ResultItem>> results,
        ArchiveMemberRoute? route = null)
    {
        ArchiveRecoveryProof? proof = null;
        try
        {
            await foreach (var batch in EnumerateArchiveResultsAsync(run, container, route, run.Cancellation.Token).ConfigureAwait(false))
            {
                foreach (var item in batch.Items)
                {
                    run.Cancellation.Token.ThrowIfCancellationRequested();
                    await PublishArchiveResultAsync(run, results, item).ConfigureAwait(false);
                }
                run.Cancellation.Token.ThrowIfCancellationRequested();
                proof = batch.Proof;
            }
        }
        catch (OperationCanceledException error) when (run.Cancellation.IsCancellationRequested)
        {
            if (InterruptedCleanupReason(error) is { } reason)
                await PublishArchiveResultAsync(run, results, ArchiveIssue(run, container, ReadCoverage.NotScanned, reason, route)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidDataException || IsFileFailure(error))
        {
            var cancelled = run.Cancellation.IsCancellationRequested;
            var reason = cancelled ? InterruptedCleanupReason(error) : LegacySnapshotCleanup.AddToFailureReason(
                error is InvalidDataException ? "压缩包内容无法确认，请检查后重试。" : FailureMessage(error), error);
            if (reason is not null)
                await PublishArchiveResultAsync(run, results, ArchiveIssue(run, container,
                    cancelled ? ReadCoverage.NotScanned : ReadCoverage.Unreadable, reason, route)).ConfigureAwait(false);
        }
        if (run.Cancellation.IsCancellationRequested) proof = null;
        await PublishArchiveMarkerAsync(run, results, proof).ConfigureAwait(false);
    }

    private static string? InterruptedCleanupReason(Exception error)
    {
        if (!LegacySnapshotCleanup.HasUnconfirmedCleanup(error)) return null;
        const string stopped = "扫描已停止，文件尚未读完。";
        var reason = LegacySnapshotCleanup.AddToFailureReason(stopped, error);
        return reason == stopped ? stopped + " 读取资源或临时文件的清理未能确认。" : reason;
    }

    private async Task ConsumeScopedArchiveBatchAsync(Run run, DiscoveredResource resource, ChannelWriter<BufferedItem<ResultItem>> results)
    {
        var batch = ScopedArchiveBatch.Copy(resource);
        ResultItem[] items;
        var publishAfterStop = false;
        try
        {
            var members = batch.Select(item => item.Member).ToArray();
            var dates = batch.ToDictionary(item => item.Member, item => ((DateTimeOffset?)item.Modified, item.CreatedUtc, item.AccessedUtc));
            items = ApplyArchiveDates(await ReadArchiveBatchAsync(run, members, run.Cancellation.Token).ConfigureAwait(false), dates);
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
                error is InvalidDataException ? "压缩包成员信息无法确认，请重新扫描。" : FailureMessage(error), error);
            publishAfterStop = LegacySnapshotCleanup.HasUnconfirmedCleanup(error);
            items = reason is null ? [] : FailedMembers(reason, cancelled ? ReadCoverage.NotScanned : ReadCoverage.Unreadable);
        }
        ResultItem[] FailedMembers(string reason, ReadCoverage coverage) => batch.Select(item => BindMember(Unknown(run,
                new DiscoveredResource(item.Member.ContainerPath, item.Member.UncompressedSize, item.Modified),
                coverage, publishAfterStop ? "本批项目：" + reason : reason), item.Member, item.Modified) with
                { CreatedUtc = item.CreatedUtc, AccessedUtc = item.AccessedUtc }).ToArray();
        var first = true;
        foreach (var item in items)
        {
            if (run.Cancellation.IsCancellationRequested && !publishAfterStop) break;
            await PublishArchiveResultAsync(run, results, item, alreadyCounted: first).ConfigureAwait(false);
            first = false;
        }
        await PublishArchiveMarkerAsync(run, results, null, ignorePassProgress: true).ConfigureAwait(false);
    }

    private async Task PublishArchiveMarkerAsync(Run run, ChannelWriter<BufferedItem<ResultItem>> results, ArchiveRecoveryProof? proof,
        bool ignorePassProgress = false, MailRecoveryProof? mailProof = null)
    {
        var markerLease = await run.Buffers.Results.AcquireAsync(1, run.SavingFailed.Token).ConfigureAwait(false);
        try { await results.WriteAsync(new(default!, markerLease, IsCompletionMarker: true, ArchiveProof: proof, IgnorePassProgress: ignorePassProgress, MailProof: mailProof), run.SavingFailed.Token).ConfigureAwait(false); }
        catch { markerLease.Dispose(); throw; }
    }

    private async Task PublishArchiveResultAsync(Run run, ChannelWriter<BufferedItem<ResultItem>> results, ResultItem item,
        bool alreadyCounted = false)
    {
        var handedOff = false;
        ByteBudget.Lease? lease = null;
        lock (gate)
        {
            run.Outstanding = checked(run.Outstanding + 1);
            if (!alreadyCounted)
            {
                run.PassCandidates = checked(run.PassCandidates + 1);
                run.Discovered = checked(run.Discovered + 1);
            }
        }
        try
        {
            lease = await run.Buffers.Results.AcquireAsync(BufferCharge.Result(item), run.SavingFailed.Token).ConfigureAwait(false);
            await results.WriteAsync(new(item, lease), run.SavingFailed.Token).ConfigureAwait(false);
            lease = null; handedOff = true;
        }
        finally
        {
            lease?.Dispose();
            if (!handedOff) lock (gate)
            {
                run.Outstanding--;
                if (!alreadyCounted) { run.PassCandidates--; run.Discovered--; }
            }
        }
    }

    private async IAsyncEnumerable<ArchiveScanBatch> EnumerateArchiveResultsAsync(Run run, DiscoveredResource container, ArchiveMemberRoute? route,
        [EnumeratorCancellation] CancellationToken token)
    {
        if (!container.ArchiveCandidate || container.IsDirectory)
            throw new ArgumentException("压缩包候选无效。");
        if (container.Error is not null)
        {
            yield return new([ArchiveIssue(run, container, ReadCoverage.Unreadable, container.Error, route)]);
            yield break;
        }
        if (reader is not IArchiveContentReader archives)
            throw new NotSupportedException("当前读取组件暂不支持压缩包内文件。");
        var before = Metadata(container.Path);
        if (before.Size != container.Size || before.Modified != container.Modified)
        {
            yield return new([ArchiveIssue(run, container, ReadCoverage.Partial, "压缩包在等待扫描时发生变化，请重新检查。", route)]);
            yield break;
        }
        const long archiveLimit = 4L * 1024 * 1024 * 1024;
        const long memberLimit = 1024L * 1024 * 1024;
        var inventory = await archives.InspectArchiveForMemberAsync(container.Path, 100000, archiveLimit, route, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (inventory is null || inventory.Entries is null || inventory.Entries.Length > 100000 ||
            inventory.ContainerSha256 is not { Length: 64 } || inventory.ContainerSha256.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("压缩包内容清单无法确认。");
        if (inventory.Route != route || !string.Equals(inventory.ContainerPath, container.Path, StringComparison.Ordinal))
            throw new InvalidDataException("压缩包来源无法确认。");
        var entries = ArchiveInventoryEntries.Freeze(inventory.Entries, token) ?? throw new InvalidDataException("压缩包内容清单无法确认。");
        var filter = new ArchiveEntryFilter(run.Info.Request);
        var pending = new List<ArchiveMemberReference>(32);
        var pendingDates = new Dictionary<ArchiveMemberReference, (DateTimeOffset? Modified, DateTimeOffset? Created, DateTimeOffset? Accessed)>();
        long pendingBytes = 0;
        var unrepresentable = 0;
        var unresolved = false;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            ArchiveEntrySelection selection;
            try { selection = filter.Select(container.Path, entry, token); }
            catch (ArgumentException error) { throw new InvalidDataException("压缩包内容清单无法确认。", error); }
            if (selection.Decision == ArchiveEntryDecision.Exclude) continue;
            if (entry.IsDirectory || entry.Size < 0)
            {
                unrepresentable++;
                continue;
            }
            ArchiveMemberReference member;
            try
            {
                member = ArchiveMemberContract.Copy(new ArchiveMemberReference { ContainerPath = container.Path,
                    ContainerSha256 = inventory.ContainerSha256, EntryIndex = entry.Index, EntryName = entry.Name,
                    UncompressedSize = entry.Size, Route = inventory.Route });
            }
            catch (ArgumentException) { unrepresentable++; continue; }
            if ((selection.Decision == ArchiveEntryDecision.Include || selection.BodyUnavailable) &&
                TryArchiveNameOnly(run, member, entry.ModifiedUtc ?? default, out var nameOnly))
            {
                yield return new([nameOnly with { CreatedUtc = entry.CreatedUtc, AccessedUtc = entry.AccessedUtc }]);
                continue;
            }
            if (selection.Decision == ArchiveEntryDecision.NeedsReview || member.UncompressedSize > memberLimit)
            {
                unresolved = true;
                var resource = new DiscoveredResource(member.ContainerPath, member.UncompressedSize, default);
                yield return new([BindMember(Unknown(run, resource, ReadCoverage.NotScanned,
                    selection.Reason ?? "压缩包内文件超过本次读取限额。"), member, entry.ModifiedUtc) with
                    { CreatedUtc = entry.CreatedUtc, AccessedUtc = entry.AccessedUtc }]);
                continue;
            }
            if (pending.Count == 32 || member.UncompressedSize > memberLimit - pendingBytes)
            {
                var batch = ApplyArchiveDates(await ReadArchiveBatchAsync(run, pending, token).ConfigureAwait(false), pendingDates);
                token.ThrowIfCancellationRequested();
                unresolved |= batch.Any(NeedsArchiveRecoveryReview);
                yield return new(batch);
                pending.Clear(); pendingDates.Clear(); pendingBytes = 0;
            }
            pending.Add(member);
            pendingDates.Add(member, (entry.ModifiedUtc, entry.CreatedUtc, entry.AccessedUtc));
            pendingBytes += member.UncompressedSize;
        }
        if (pending.Count != 0)
        {
            var batch = ApplyArchiveDates(await ReadArchiveBatchAsync(run, pending, token).ConfigureAwait(false), pendingDates);
            token.ThrowIfCancellationRequested();
            unresolved |= batch.Any(NeedsArchiveRecoveryReview);
            yield return new(batch);
        }
        if (inventory.Partial || unrepresentable != 0)
        {
            yield return new([ArchiveIssue(run, container, ReadCoverage.Partial,
                inventory.Partial ? "压缩包成员列表不完整，请检查后重试。" : $"压缩包内有 {unrepresentable:N0} 项无法确认，请检查。",
                inventory.Route)]);
            yield break;
        }
        if (!unresolved && run.IsRecoveryRun && store is IArchiveRecoveryStore)
        {
            var confirmed = await archives.InspectArchiveForMemberAsync(container.Path, 100000, archiveLimit, inventory.Route, token).ConfigureAwait(false);
            if (confirmed is null || confirmed.Entries is null || confirmed.Entries.Length > 100000 ||
                confirmed.Partial || confirmed.Route != inventory.Route || !string.Equals(confirmed.ContainerPath, inventory.ContainerPath, StringComparison.Ordinal) ||
                !string.Equals(confirmed.ContainerSha256, inventory.ContainerSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("压缩包在扫描期间发生变化，请重新检查。");
            if (confirmed.Entries.Length != entries.Length) throw new IOException("压缩包内容清单无法确认，请重新检查。");
            for (var index = 0; index < confirmed.Entries.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                if (confirmed.Entries[index] != entries[index])
                    throw new IOException("压缩包内容清单无法确认，请重新检查。");
            }
            token.ThrowIfCancellationRequested();
            yield return new([], new ArchiveRecoveryProof(inventory.ContainerPath, inventory.ContainerSha256) { Route = inventory.Route });
        }
    }

    private async Task<ResultItem> ReadScopedArchiveMemberAsync(Run run, DiscoveredResource resource)
    {
        var member = ArchiveMemberContract.Copy(resource.ArchiveMember ?? throw new ArgumentException("压缩包成员候选无效。"));
        if (resource.Path != member.ContainerPath || resource.Size != member.UncompressedSize || resource.IsDirectory || resource.ArchiveCandidate)
            throw new ArgumentException("压缩包成员候选无效。");
        if (resource.Excluded)
            return BindMember(Unknown(run, resource, ReadCoverage.Excluded, resource.Error ?? "已按设置排除。", MatchStatus.NotMatched), member, resource.Modified)
                with { CreatedUtc = resource.CreatedUtc, AccessedUtc = resource.AccessedUtc };
        if (resource.Error is not null)
            return BindMember(Unknown(run, resource, resource.FailureKind is null ? ReadCoverage.NotScanned : ReadCoverage.Unreadable, resource.Error), member, resource.Modified)
                with { CreatedUtc = resource.CreatedUtc, AccessedUtc = resource.AccessedUtc };
        if (TryArchiveNameOnly(run, member, resource.Modified, out var nameOnly))
            return nameOnly with { CreatedUtc = resource.CreatedUtc, AccessedUtc = resource.AccessedUtc };
        if (member.UncompressedSize > 1024L * 1024 * 1024)
            return BindMember(Unknown(run, resource, ReadCoverage.NotScanned, "压缩包内文件超过本次读取限额。"), member, resource.Modified)
                with { CreatedUtc = resource.CreatedUtc, AccessedUtc = resource.AccessedUtc };
        try
        {
            var result = await ReadArchiveBatchAsync(run, [member], run.Cancellation.Token).ConfigureAwait(false);
            return result.Single() with { Modified = resource.Modified, CreatedUtc = resource.CreatedUtc, AccessedUtc = resource.AccessedUtc };
        }
        catch (InvalidDataException error)
        {
            if (run.Cancellation.IsCancellationRequested && LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
                throw new OperationCanceledException("停止时清理状态无法确认。", error, run.Cancellation.Token);
            run.Cancellation.Token.ThrowIfCancellationRequested();
            var reason = LegacySnapshotCleanup.AddToFailureReason("压缩包成员信息无法确认，请重新扫描。", error);
            return BindMember(Unknown(run, resource, ReadCoverage.Unreadable, reason), member, resource.Modified)
                with { CreatedUtc = resource.CreatedUtc, AccessedUtc = resource.AccessedUtc };
        }
    }

    private static ResultItem[] ApplyArchiveDates(ResultItem[] results, IReadOnlyDictionary<ArchiveMemberReference, (DateTimeOffset? Modified, DateTimeOffset? Created, DateTimeOffset? Accessed)> dates) =>
        results.Select(item => item.ArchiveMember is { } member && dates.TryGetValue(member, out var date)
            ? item with { Modified = date.Modified ?? default, CreatedUtc = date.Created, AccessedUtc = date.Accessed }
            : throw new InvalidDataException("压缩包成员日期来源无法确认。")).ToArray();

    private static bool NeedsArchiveRecoveryReview(ResultItem item) => item.Match == MatchStatus.Undetermined ||
        item.Coverage is ReadCoverage.Partial or ReadCoverage.Unreadable or ReadCoverage.NotScanned;

    private static bool TryArchiveNameOnly(Run run, ArchiveMemberReference member, DateTimeOffset modified, out ResultItem item)
    {
        item = null!;
        var resource = new DiscoveredResource(member.ContainerPath, member.UncompressedSize, modified);
        if (run.HashRules.Length == 0 && run.Matcher is null)
        {
            item = BindMember(new ResultItem { JobId = run.Info.Id, Path = resource.Path, Size = resource.Size,
                Modified = resource.Modified, Match = MatchStatus.Matched, Coverage = ReadCoverage.Complete,
                MatchCount = 0, Provider = "文件条件" }, member, modified);
            return true;
        }
        Search.Engine.MatchEvaluation evaluation;
        if (run.HashRules.Length != 0)
        {
            var eligible = run.Names.MatchArchiveMember(member, run.Cancellation.Token);
            if (run.HashRules.Select((rule, index) => rule is not null && (eligible & (1UL << index)) != 0).Any(value => value)) return false;
            evaluation = EvaluateNamesWithoutHashes(run, eligible);
        }
        else
        {
            if (run.Matcher is not { } matcher) return false;
            var context = matcher.PrepareArchiveMember(member, run.Cancellation.Token);
            if (matcher.NeedsBody(context)) return false;
            evaluation = matcher.EvaluateEmpty(context);
        }
        item = BindMember(NameRuleResult(run, resource, (resource.Size, resource.Modified), evaluation), member, modified);
        return true;
    }

    // The archive reader keeps the extracted files and results private until source validation and cleanup finish.
    private async Task<ResultItem[]> ReadArchiveBatchAsync(Run run, IReadOnlyList<ArchiveMemberReference> members,
        CancellationToken token)
    {
        if (reader is not IArchiveContentReader archives)
            throw new NotSupportedException("当前读取组件暂不支持压缩包内文件。");
        const long archiveLimit = 4L * 1024 * 1024 * 1024;
        const long memberLimit = 1024L * 1024 * 1024;
        var ready = new Dictionary<ArchiveMemberReference, ResultItem>();
        var toRead = new List<ArchiveMemberReference>(members.Count);
        foreach (var member in members)
        {
            if (TryArchiveNameOnly(run, member, default, out var nameOnly)) { ready.Add(member, nameOnly); continue; }
            var resource = new DiscoveredResource(member.ContainerPath, member.UncompressedSize, default, ArchiveMember: member);
            var indexed = await TryIndexContainerNonMatchAsync(run, resource).ConfigureAwait(false);
            if (indexed is not null) ready.Add(member, BindMember(indexed, member));
            else toRead.Add(member);
        }
        if (toRead.Count == 0) return members.Select(member => ready[member]).ToArray();
        if (run.HashRules.Length != 0)
        {
            var hashes = await ReadArchiveHashesAsync(run, archives, toRead, token).ConfigureAwait(false);
            foreach (var item in hashes) ready.Add(item.ArchiveMember!, item);
            return members.Select(member => ready[member]).ToArray();
        }
        var results = await archives.ReadArchiveMemberContentAsync(toRead, archiveLimit, memberLimit, memberLimit,
            TextReadOptions.From(run.Info.Request), async (member, session, memberToken) =>
            {
                memberToken.ThrowIfCancellationRequested();
                var resource = new DiscoveredResource(member.ContainerPath, member.UncompressedSize, default);
                ResultItem item;
                try { item = await ReadAsync(run, resource, archive: member, archiveSession: session).ConfigureAwait(false); }
                catch (Exception error) when (IsFileFailure(error) &&
                    !(memberToken.IsCancellationRequested && LegacySnapshotCleanup.HasUnconfirmedCleanup(error)))
                {
                    memberToken.ThrowIfCancellationRequested();
                    item = Unknown(run, resource, ReadCoverage.Unreadable,
                        LegacySnapshotCleanup.AddToFailureReason(FailureMessage(error), error));
                }
                return BindMember(item, member);
            }, token).ConfigureAwait(false);
        if (results is null || results.Length != toRead.Count)
            throw new InvalidDataException("压缩包成员检查结果不完整，请重新检查。");
        var expected = toRead.ToHashSet();
        var byMember = new Dictionary<ArchiveMemberReference, ArchiveMemberOutcome<ResultItem>>();
        if (expected.Count != toRead.Count) throw new InvalidDataException("压缩包成员检查请求重复。");
        foreach (var result in results)
            if (result is null || result.Member is null || !expected.Contains(result.Member) ||
                !byMember.TryAdd(result.Member, result) || result.Failure is { } failure && !Enum.IsDefined(failure) ||
                result.Failure is not null && result.Value is not null)
                throw new InvalidDataException("压缩包成员检查结果不完整，请重新检查。");
        return members.Select(member =>
        {
            if (ready.TryGetValue(member, out var named)) return named;
            var result = byMember[member];
            if (result.Failure is null)
            {
                var item = result.Value ?? throw new InvalidDataException("压缩包成员检查结果无效。");
                if (item.ArchiveMember != result.Member || item.Id != ArchiveMemberContract.ResultId(result.Member))
                    throw new InvalidDataException("压缩包成员检查结果来源不一致。");
                return item;
            }
            var resource = new DiscoveredResource(result.Member.ContainerPath, result.Member.UncompressedSize, default);
            var reason = ArchiveMemberFailureReason(result.Failure.Value);
            return BindMember(Unknown(run, resource, ReadCoverage.Unreadable, reason), result.Member);
        }).ToArray();
    }

    private static string ArchiveMemberFailureReason(ArchiveMemberFailure failure) => failure switch
    {
        ArchiveMemberFailure.Unsupported => "压缩包内文件暂不支持读取。",
        ArchiveMemberFailure.LimitReached => "压缩包内文件超过本次读取限额。",
        ArchiveMemberFailure.Corrupt => "压缩包内文件已损坏。",
        _ => "压缩包内文件读取失败。"
    };

    private static ResultItem ArchiveIssue(Run run, DiscoveredResource container, ReadCoverage coverage, string reason,
        ArchiveMemberRoute? route = null)
    {
        if (!PreviewLayoutContract.WellFormed(container.Path)) throw new UnrepresentableScanPathException();
        return Unknown(run, container, coverage, reason) with { Id = ArchiveMemberContract.ContainerIssueId(container.Path, route) };
    }

    private static ResultItem BindMember(ResultItem item, ArchiveMemberReference reference, DateTimeOffset? modified = null)
    {
        var member = ArchiveMemberContract.Copy(reference);
        return item with { Id = ArchiveMemberContract.ResultId(member), Path = member.ContainerPath,
            Size = member.UncompressedSize, Modified = modified ?? default, CreatedUtc = null, AccessedUtc = null, ArchiveMember = member,
            Provider = item.Provider == FileHashContract.Provider && item.FileHashes is null ? null : item.Provider };
    }
}
