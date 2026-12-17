using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;
using Search.Engine;

namespace Search.Application;

// Host uses a private single-slot wrapper; the owner and ticket never cross IPC.
public sealed partial class JobCoordinator
{
    internal sealed record SnapshotNavigationHandle(Guid Owner, Guid Ticket, DocumentSnapshotSlot.Identity Identity,
        string RecordDigest, string RequestDigest, HitNavigationResponse FirstPage);

    internal async Task<SnapshotNavigationHandle?> CaptureSnapshotNavigationAsync(DocumentSnapshotSlot slot, Guid owner,
        HitNavigationRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(slot);
        HitNavigationContract.Validate(request);
        token.ThrowIfCancellationRequested();
        var item = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new KeyNotFoundException("记录不存在，请重新选择文件。");
        var frozen = RequestSnapshot.Copy(GetJob(request.JobId, token).Request);
        if (item.ArchiveMember is not null || item.MailAttachment is not null) return null;
        RequireCompleteObservation(item);
        // No old SHA, legacy provider or hasher means existing uncached navigation remains authoritative.
        if (fileHasher is null || item.IsDirectory || item.DeferredSearch is not null ||
            item.Provider != "document:segments-v1" || item.Coverage != ReadCoverage.Partial || item.CountComplete ||
            item.ScanLayoutIdentity?.StartsWith("v2:", StringComparison.Ordinal) == true ||
            item.SourceHash is not { Length: 64 } saved || !saved.All(Uri.IsHexDigit)) return null;
        if (item.JobId != request.JobId || item.Id != request.ItemId || item.Sequence != request.Sequence ||
            !string.Equals(saved, request.ExpectedSourceHash, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(item.Provider, request.ExpectedProvider, StringComparison.Ordinal))
            throw new ArgumentException("文件记录已变化，请重新选择。");
        var recordDigest = SnapshotDigest(item);
        var requestDigest = SnapshotDigest(frozen);
        var ids = RuleIds(frozen);
        var root = SnapshotRoot(ids, request.RuleId);
        var matcher = RequestSnapshot.Create(frozen, token).Matcher ?? throw new ArgumentException("这次查找没有正文条件。");
        var context = matcher.Prepare(item.Path, token);
        if (!matcher.NeedsBody(context)) throw new ArgumentException("这条记录没有适用的正文条件。");
        ContentReadSession? source = null;
        try
        {
            var captured = await FindDocumentSnapshot.RunAsync(slot, owner,
                async (path, cancellation) =>
                {
                    // The reservation is acquired before any potentially expensive source access.
                    if (!await VerifySnapshotSourceAsync(item, saved, recordDigest, requestDigest, cancellation).ConfigureAwait(false))
                        throw new SnapshotSourceChangedException();
                    return source = await reader.OpenAsync(path, ResultContentReadOptions.From(frozen, item), cancellation).ConfigureAwait(false);
                },
                new(owner, item.JobId, item.Id, item.Sequence, item.Path, item.Size, item.Modified, request.RuleId),
                new(request.JobId, request.ItemId, request.Sequence, frozen, request.RuleId),
                saved, item.Provider, request.ExpectedLayoutHash,
                async (body, ranges, cancellation) =>
                {
                    var current = source ?? throw new InvalidDataException("文档读取尚未开始。");
                    var page = await matcher.NavigateAsync(body, context, SnapshotCursor(request), request.Backward,
                        request.PageSize, root, () => current.Coverage == ReadCoverage.Complete,
                        AllowedOccurrences(ranges), cancellation).ConfigureAwait(false);
                    return SnapshotLocations(item, ids, page, current, ranges);
                },
                (identity, cancellation) => VerifySnapshotSourceAsync(item, identity.SourceHash, recordDigest, requestDigest, cancellation),
                token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                var first = SnapshotResponse(item, request, captured.Identity, captured.Match);
                token.ThrowIfCancellationRequested();
                return new(owner, captured.Ticket, captured.Identity, recordDigest, requestDigest, first);
            }
            catch { slot.Abandon(owner, captured.Ticket, captured.Identity); throw; }
        }
        catch (SnapshotBudgetUnavailableException) { return null; }
        catch (SnapshotCapacityUnavailableException) { return null; }
    }

    internal async Task<HitNavigationResponse?> NavigateSnapshotAsync(DocumentSnapshotSlot slot,
        SnapshotNavigationHandle handle, HitNavigationRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentNullException.ThrowIfNull(handle);
        HitNavigationContract.Validate(request);
        token.ThrowIfCancellationRequested();
        var identity = handle.Identity;
        if (handle.Owner != identity.OwnerId || request.JobId != identity.JobId || request.ItemId != identity.ItemId ||
            request.Sequence != identity.Sequence || request.RuleId != identity.RuleId ||
            !string.Equals(request.ExpectedSourceHash, identity.SourceHash, StringComparison.OrdinalIgnoreCase) ||
            request.ExpectedProvider != identity.Provider || request.ExpectedLayoutHash is { } layout &&
            !string.Equals(layout, identity.LayoutHash, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("文件位置已变化，请重新查看。");
        // This rejects wrong or expired tickets before database access; UseAsync rechecks under
        // the slot gate so a concurrent reset cannot turn preflight into an authorization claim.
        if (!slot.HasCurrent(handle.Owner, handle.Ticket, identity)) return null;
        ResultItem item;
        ScanRequest frozen;
        string[] ids;
        int? root;
        CompiledRuleMatcher matcher;
        RuleMatchContext context;
        try
        {
            item = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
                ?? throw new KeyNotFoundException("记录不存在，请重新选择文件。");
            frozen = RequestSnapshot.Copy(GetJob(request.JobId, token).Request);
            ids = RuleIds(frozen);
            root = SnapshotRoot(ids, request.RuleId);
            matcher = RequestSnapshot.Create(frozen, token).Matcher ?? throw new ArgumentException("这次查找没有正文条件。");
            context = matcher.Prepare(item.Path, token);
            if (!matcher.NeedsBody(context)) throw new ArgumentException("这条记录没有适用的正文条件。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A failed record/rule lookup cannot justify retaining this ticket. Preserve the original error.
            slot.Abandon(handle.Owner, handle.Ticket, identity);
            throw;
        }
        async Task<bool> Verify(DocumentSnapshotSlot.Identity current, CancellationToken cancellation)
        {
            try
            {
                return await VerifySnapshotSourceAsync(item, current.SourceHash, handle.RecordDigest, handle.RequestDigest, cancellation).ConfigureAwait(false);
            }
            // Let the slot classify cancellation before retirement. Retiring here could make
            // an unrelated cancellation look like one caused by slot invalidation.
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Missing file, rejected path, permission and transient I/O are all unverified.
                // Retire only this ticket and rethrow unchanged; a retry may capture afresh.
                slot.Abandon(handle.Owner, handle.Ticket, identity);
                throw;
            }
        }

        DocumentSnapshotSlot.UseResult<HitNavigationResponse> result;
        try
        {
            result = await slot.UseAsync(handle.Owner, handle.Ticket, identity, Verify, async (session, cancellation) =>
            {
                var page = await matcher.NavigateAsync(session.Reader, context, SnapshotCursor(request), request.Backward,
                    request.PageSize, root, () => session.Coverage == ReadCoverage.Complete,
                    AllowedOccurrences(session.MatchRanges), cancellation).ConfigureAwait(false);
                var locations = SnapshotLocations(item, ids, page, session, session.MatchRanges);
                // Recheck both durable facts and full source after matching; no cached caller boolean is trusted.
                if (!await Verify(identity, cancellation).ConfigureAwait(false))
                    throw new SnapshotSourceChangedException();
                return SnapshotResponse(item, request, identity, locations);
            }, token).ConfigureAwait(false);
        }
        catch (SnapshotSourceChangedException)
        {
            slot.Abandon(handle.Owner, handle.Ticket, identity);
            throw new ArgumentException("文件内容或记录已变化，请重新检查。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            // A cancellation not attributable to this caller or a retired slot is an error.
            slot.Abandon(handle.Owner, handle.Ticket, identity);
            throw;
        }
        if (result.Status == DocumentSnapshotSlot.ReadStatus.SourceChanged)
            throw new ArgumentException("文件内容或记录已变化，请重新检查。");
        return result.Status == DocumentSnapshotSlot.ReadStatus.Ready ? result.Value : null;
    }

    private async Task<bool> VerifySnapshotSourceAsync(ResultItem original, string sourceHash,
        string recordDigest, string requestDigest, CancellationToken token)
    {
        if (fileHasher is null) return false;
        token.ThrowIfCancellationRequested();
        bool RecordMatches()
        {
            var current = store.GetItem(original.JobId, original.Id, original.Sequence, token);
            return current is not null && SnapshotDigest(current) == recordDigest &&
                SnapshotDigest(RequestSnapshot.Copy(GetJob(original.JobId, token).Request)) == requestDigest;
        }
        if (!RecordMatches()) return false;
        // Production wiring must inject LocalFileHasher, whose implementation validates local
        // paths, rejects links and checks the open handle and its current path after hashing.
        var algorithms = new[] { FileHashAlgorithm.Sha256 };
        var result = FileHashResolver.ValidateRead(await fileHasher.ReadAsync(original.Path, algorithms, token).ConfigureAwait(false), algorithms);
        token.ThrowIfCancellationRequested();
        return result.Bytes == original.Size && result.Modified == original.Modified.ToUniversalTime() &&
            string.Equals(result.Values.Single().Value, sourceHash, StringComparison.OrdinalIgnoreCase) && RecordMatches();
    }

    private static string SnapshotDigest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Protocol.Json)));
    private static int? SnapshotRoot(string[] ids, string? ruleId)
    {
        if (ruleId is null) return null;
        var index = Array.FindIndex(ids, id => string.Equals(id, ruleId, StringComparison.Ordinal));
        return index >= 0 ? index : throw new ArgumentException("规则不属于这次查找，请重新选择。");
    }
    private static NavigationCursor? SnapshotCursor(HitNavigationRequest request) =>
        request.Cursor is { } cursor ? new NavigationCursor(cursor.Offset, cursor.Length) : null;

    private sealed record SnapshotPage(HitNavigationLocation[] Locations, long Count, bool Previous, bool Next, long? FirstOrdinal);
    private static SnapshotPage SnapshotLocations(ResultItem item, string[] ids, NavigationEvaluation page, ContentReadSession session,
        IReadOnlyList<ContentRange> ranges)
    {
        if (session.Protected || session.Coverage != item.Coverage || page.Evaluation.CountComplete != item.CountComplete ||
            !MatchesStoredRules(item, page.Evaluation, ids) ||
            (item.MetadataMatches?.Sources ?? Search.Contracts.MatchSource.None) != (Search.Contracts.MatchSource)(int)page.Evaluation.MetadataSources ||
            page.Page.Count != page.Contexts.Count)
            throw new InvalidDataException("读取结果与原记录不一致，请重新检查。");
        var locations = page.Page.Select((hit, index) => new HitNavigationLocation(hit.Offset, hit.Length, hit.Word,
            HitLabel(session.DescribeOffset(hit.Offset)), hit.RuleIndexes.Select(root => ids[root]).ToArray(),
            page.Contexts[index].Offset, page.Contexts[index].Text)).ToArray();
        return new(AttachContentRanges(locations, session.Provider, ranges), page.EligibleCount, page.HasPrevious, page.HasNext, page.FirstOrdinal);
    }
    private static HitNavigationResponse SnapshotResponse(ResultItem item, HitNavigationRequest request,
        DocumentSnapshotSlot.Identity identity, SnapshotPage page)
    {
        var comparison = item.ScanLayoutIdentity is { Length: 67 } old && old.StartsWith("v1:", StringComparison.Ordinal) &&
            old.AsSpan(3).ToArray().All(Uri.IsHexDigit)
            ? string.Equals(old[3..], identity.IntrinsicHash, StringComparison.OrdinalIgnoreCase)
                ? ScanLayoutComparison.Same : ScanLayoutComparison.Different
            : ScanLayoutComparison.Unknown;
        var response = new HitNavigationResponse(page.Locations, page.Count, page.Previous, page.Next,
            identity.SourceHash, identity.Provider, identity.Coverage, identity.LayoutHash)
            { ScanLayoutComparison = comparison, FirstOrdinal = page.FirstOrdinal };
        HitNavigationContract.Validate(response, request);
        return response;
    }
}
