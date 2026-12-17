using System.Text.Json;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    // Only used for navigation-bound continuation; ordinary preview keeps the existing path.
    private async Task<PreviewResponse> PreviewVerifiedLayoutAsync(PreviewRequest request, CancellationToken token)
    {
        PreviewLayoutContract.Validate(request);
        token.ThrowIfCancellationRequested();
        if (request.CurrentRules) return await PreviewCurrentRulesLayoutAsync(request, token).ConfigureAwait(false);
        var frozen = RequestSnapshot.Copy(GetJob(request.JobId, token).Request);
        var item = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new KeyNotFoundException("结果不存在，请重新选择文件。");
        if (item.ArchiveMember is not null || item.MailAttachment is not null)
            return await PreviewArchiveLayoutAsync(item, request, frozen, token).ConfigureAwait(false);
        if (!request.CurrentSource) RequireCompleteObservation(item);
        if (!request.CurrentSource && item.DeferredSearch is not null || item.JobId != request.JobId || item.Id != request.ItemId || item.Sequence != request.Sequence)
            throw new ArgumentException("文件记录已变化，请重新选择。");
        var documentPartial = item.Provider == "document:segments-v1" && item.Coverage == ReadCoverage.Partial && !item.CountComplete;
        var textPartial = item.Provider == "text" && item.Coverage == ReadCoverage.Partial && !item.CountComplete;
        var ordinaryWithSavedLayout = HasConfirmedOrdinaryLayout(item, frozen, request.LayoutRuleId);
        if (item.IsDirectory || item.Coverage == ReadCoverage.Excluded || item.Provider == FileHashContract.Provider ||
            request.FindLayout && !request.CurrentSource && item.SourceHash is not null &&
                (!string.Equals(item.SourceHash, request.ExpectedSourceHash, StringComparison.OrdinalIgnoreCase) ||
                 item.Provider is not null && !DocumentRecord.CurrentFindProviderMatches(item.Provider, request.ExpectedProvider!)) ||
            !request.FindLayout && (item.Provider == RuleSet.NameOnlyProvider ||
                !documentPartial && !textPartial && !ordinaryWithSavedLayout && (item.Coverage != ReadCoverage.Complete || !item.CountComplete) ||
                !string.Equals(item.SourceHash, request.ExpectedSourceHash, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(item.Provider, request.ExpectedProvider, StringComparison.Ordinal)))
            throw new ArgumentException("文件记录已变化，请重新选择。");
        var ids = RuleIds(frozen);
        if (request.LayoutRuleId is { } rule && !ids.Contains(rule, StringComparer.Ordinal))
            throw new ArgumentException("规则不属于这次查找，请重新选择。");
        var identity = new HitNavigationRequest(request.JobId, request.ItemId, request.Sequence!.Value,
            request.ExpectedSourceHash!, request.ExpectedProvider!, request.LayoutRuleId, null, false,
            ExpectedLayoutHash: request.ExpectedLayoutHash);
        await using var session = await reader.OpenAsync(item.Path, ResultContentReadOptions.From(frozen, item), token).ConfigureAwait(false);
        if (session.Protected || session.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned or ReadCoverage.Excluded)
            throw new ArgumentException(session.Reason ?? "这个文件暂时无法读取。");
        var before = Metadata(item.Path);
        VerifiedLayoutExcerpt.Excerpt? excerpt = null;
        PreviewResponse? invalidation = null;
        var partialBoundary = false;
        if (!request.CurrentSource && (before.Size != item.Size || before.Modified != item.Modified))
        {
            invalidation = ChangedSourcePreview(request);
        }
        else
        {
            var layoutChanged = false;
            try { excerpt = await VerifiedLayoutExcerpt.ReadAsync(session, request, identity, frozen, token,
                !request.FindLayout && !request.CurrentSource && ordinaryWithSavedLayout && item.Provider == "document:segments-v1"
                    ? item.ScanLayoutIdentity![3..] : null,
                requireUngrouped: item.ScanLayoutIdentity?.StartsWith("v1:", StringComparison.Ordinal) == true).ConfigureAwait(false); }
            catch (PreviewLayoutChangedException) { layoutChanged = true; }
            catch (InvalidDataException) when (session.SourceChangedDuringRead) { }
            token.ThrowIfCancellationRequested();
            // Missing content or SHA cannot establish that the source or layout changed.
            var sourceHash = session.SourceHash;
            var currentAvailable = session.ContentStatusAt(request.Offset) == PreviewContentStatus.Available;
            var sourceReadable = currentAvailable || session.ContentStatusAt(0) == PreviewContentStatus.Available;
            partialBoundary = !layoutChanged && session.Provider == "text" && session.Coverage == ReadCoverage.Partial &&
                request.Offset > 0 && session.ContentStatusAt(0) == PreviewContentStatus.Available && !currentAvailable &&
                excerpt is { Text.Length: 0, HasMore: false } && excerpt.Offset == request.Offset;
            if (session.SourceChangedDuringRead)
                invalidation = ChangedSourcePreview(request);
            else if (session.Protected || !sourceReadable ||
                sourceHash is not { Length: 64 } || !sourceHash.All(Uri.IsHexDigit))
                throw new IOException("暂时无法确认当前内容，请稍后重试。");
            if (before != Metadata(item.Path) || !string.Equals(sourceHash, request.ExpectedSourceHash, StringComparison.OrdinalIgnoreCase))
                invalidation = ChangedSourcePreview(request);
            else if (layoutChanged || !request.FindLayout && session.Coverage != item.Coverage ||
                !string.Equals(session.Provider, request.ExpectedProvider, StringComparison.Ordinal))
                invalidation = ChangedPreviewLayout(request);
            else if (!currentAvailable && !partialBoundary)
                throw new IOException("暂时无法确认当前内容，请稍后重试。");
        }
        token.ThrowIfCancellationRequested();
        var latest = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
        if (!request.CurrentSource) RequireCompleteObservation(latest);
        if (!request.CurrentSource && latest.DeferredSearch is not null ||
            request.CurrentSource && !JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latest, Protocol.Json)) ||
            latest.JobId != item.JobId || latest.Id != item.Id ||
            latest.Sequence != item.Sequence || latest.Path != item.Path || latest.Size != item.Size || latest.Modified != item.Modified ||
            latest.Coverage != item.Coverage || latest.CountComplete != item.CountComplete || latest.Match != item.Match ||
            latest.ScanLayoutIdentity != item.ScanLayoutIdentity || latest.SelectedContentSource != item.SelectedContentSource ||
            latest.MatchCount != item.MatchCount || !latest.RuleResults.SequenceEqual(item.RuleResults) ||
            (latest.MetadataMatches?.Sources ?? MatchSource.None) != (item.MetadataMatches?.Sources ?? MatchSource.None) ||
            !string.Equals(latest.SourceHash, item.SourceHash, StringComparison.OrdinalIgnoreCase) || latest.Provider != item.Provider)
            throw new ArgumentException("文件记录已变化，请重新选择。");
        var currentRequest = RequestSnapshot.Copy(GetJob(request.JobId, token).Request);
        if (!JsonSerializer.SerializeToUtf8Bytes(currentRequest, Protocol.Json).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json)))
            throw new ArgumentException("查找条件已变化，请重新选择。");
        token.ThrowIfCancellationRequested();
        if (invalidation is not null) return invalidation;
        var verified = excerpt ?? throw new InvalidOperationException("预览内容无法确认，请重试。");
        if (partialBoundary)
        {
            var boundary = new PreviewResponse("", request.Offset, false, false, "已到本次读取内容的末尾。", [],
                verified.LayoutHash, ReadCoverage.Partial) { ContentStatus = PreviewContentStatus.Unavailable, PartialReadBoundary = true };
            PreviewLayoutContract.Validate(boundary, request);
            token.ThrowIfCancellationRequested();
            return boundary;
        }
        var reason = session.Reason;
        if (reason is { Length: > 1024 } || reason is not null && !PreviewLayoutContract.WellFormed(reason))
            reason = session.Coverage == ReadCoverage.Partial ? "仅显示已读取的内容。" : null;
        var response = new PreviewResponse(verified.Text, verified.Offset, verified.HasMore, false, reason, [],
            verified.LayoutHash, session.Coverage) { ContentStatus = session.ContentStatusAt(verified.Offset) };
        PreviewLayoutContract.Validate(response, request);
        token.ThrowIfCancellationRequested();
        return response;
    }

    private async Task<PreviewResponse> PreviewCurrentRulesLayoutAsync(PreviewRequest request, CancellationToken token)
    {
        var frozen = RequestSnapshot.Copy(GetJob(request.JobId, token).Request);
        var item = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new KeyNotFoundException("结果不存在，请重新选择文件。");
        if (item.ArchiveMember is not null || item.MailAttachment is not null)
            return await PreviewArchiveLayoutAsync(item, request, frozen, token).ConfigureAwait(false);
        if (item.IsDirectory || item.Coverage == ReadCoverage.Excluded || item.Provider == FileHashContract.Provider ||
            item.JobId != request.JobId || item.Id != request.ItemId || item.Sequence != request.Sequence)
            throw new ArgumentException("这个结果没有可查找的正文。");
        if (reader is not ILocalContentPathGuard guard)
            throw new NotSupportedException("当前读取组件无法确认本机文件位置。");
        var localPath = guard.ValidateLocalPath(item.Path);
        token.ThrowIfCancellationRequested();
        if (request.LayoutRuleId is { } rule && !RuleIds(frozen).Contains(rule, StringComparer.Ordinal))
            throw new ArgumentException("规则不属于这次查找，请重新选择。");
        var original = JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json);
        var identity = new HitNavigationRequest(request.JobId, request.ItemId, request.Sequence!.Value,
            request.ExpectedSourceHash, request.ExpectedProvider, request.LayoutRuleId, null, false,
            ExpectedLayoutHash: request.ExpectedLayoutHash) { CurrentRules = true };
        await using var session = await reader.OpenAsync(localPath, ResultContentReadOptions.From(frozen, item), token).ConfigureAwait(false);
        if (session.Protected || session.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned or ReadCoverage.Excluded)
            throw new IOException(session.Reason ?? "这个文件暂时无法读取。");
        var before = Metadata(localPath);
        VerifiedLayoutExcerpt.Excerpt? excerpt = null;
        var changedLayout = false;
        try { excerpt = await VerifiedLayoutExcerpt.ReadAsync(session, request, identity, frozen, token).ConfigureAwait(false); }
        catch (PreviewLayoutChangedException) { changedLayout = true; }
        catch (InvalidDataException) when (session.SourceChangedDuringRead) { }
        token.ThrowIfCancellationRequested();
        var sourceChanged = session.SourceChangedDuringRead;
        if (!sourceChanged)
        {
            if (session.SourceHash is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit))
                throw new IOException("暂时无法确认当前内容，请稍后重试。");
            sourceChanged = before != Metadata(localPath) || !string.Equals(hash, request.ExpectedSourceHash, StringComparison.OrdinalIgnoreCase);
        }
        var layoutChanged = changedLayout || session.Provider != request.ExpectedProvider;
        var latest = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
        if (!original.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latest, Protocol.Json)) ||
            !JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(GetJob(request.JobId, token).Request, Protocol.Json)))
            throw new ArgumentException("查找记录已变化，请重新选择。");
        token.ThrowIfCancellationRequested();
        if (sourceChanged) return ChangedSourcePreview(request);
        if (session.ContentStatusAt(0) != PreviewContentStatus.Available)
            throw new IOException("暂时无法确认当前内容，请稍后重试。");
        if (layoutChanged) return ChangedPreviewLayout(request);
        var verified = excerpt ?? throw new IOException("暂时无法确认当前内容，请稍后重试。");
        var available = session.ContentStatusAt(request.Offset) == PreviewContentStatus.Available;
        if (!available && session.Provider == "text" && session.Coverage == ReadCoverage.Partial && request.Offset > 0 &&
            verified.Text.Length == 0 && !verified.HasMore && verified.Offset == request.Offset)
        {
            var boundary = new PreviewResponse("", request.Offset, false, false, "已到本次读取内容的末尾。", [],
                verified.LayoutHash, ReadCoverage.Partial) { ContentStatus = PreviewContentStatus.Unavailable, PartialReadBoundary = true };
            PreviewLayoutContract.Validate(boundary, request);
            return boundary;
        }
        if (!available) throw new IOException("暂时无法确认当前内容，请稍后重试。");
        var reason = session.Reason;
        if (reason is { Length: > 1024 } || reason is not null && !PreviewLayoutContract.WellFormed(reason))
            reason = session.Coverage == ReadCoverage.Partial ? "仅显示已读取的内容。" : null;
        var response = new PreviewResponse(verified.Text, verified.Offset, verified.HasMore, false, reason, [],
            verified.LayoutHash, session.Coverage) { ContentStatus = PreviewContentStatus.Available };
        PreviewLayoutContract.Validate(response, request);
        return response;
    }

    private static PreviewResponse ChangedSourcePreview(PreviewRequest request)
    {
        var response = new PreviewResponse("", request.Offset, false, true, "文件状态已变化，请重新检查。", []) { ContentStatus = PreviewContentStatus.Unavailable };
        PreviewLayoutContract.Validate(response, request);
        return response;
    }

    private static PreviewResponse ChangedPreviewLayout(PreviewRequest request)
    {
        var response = new PreviewResponse("", request.Offset, false, false, "读取结果已变化，请重新查看。", [], LayoutChanged: true) { ContentStatus = PreviewContentStatus.Unavailable };
        PreviewLayoutContract.Validate(response, request);
        return response;
    }
}
