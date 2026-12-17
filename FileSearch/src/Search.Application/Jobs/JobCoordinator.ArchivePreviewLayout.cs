using System.Text.Json;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private static void RequireArchiveMember(ArchiveMemberReference expected, ArchiveMemberReference actual)
    {
        if (actual != expected) throw new InvalidDataException("压缩包内文件信息不一致，请重新扫描。");
    }

    private async Task<PreviewResponse> PreviewArchiveLayoutAsync(ResultItem item, PreviewRequest request,
        ScanRequest frozen, CancellationToken token)
    {
        if (item.ArchiveMember is null && item.MailAttachment is null || item.JobId != request.JobId || item.Id != request.ItemId ||
            item.Sequence != request.Sequence || item.IsDirectory || item.Coverage == ReadCoverage.Excluded ||
            item.Provider == FileHashContract.Provider || !request.CurrentSource && !request.CurrentRules && item.DeferredSearch is not null)
            throw new ArgumentException("文件记录已变化，请重新选择。");
        var member = item.ArchiveMember is null ? null : ArchiveMemberContract.Copy(item.ArchiveMember);
        var mail = item.MailAttachment is null ? null : MailAttachmentContract.CopyResult(item);
        if (member is not null && (mail is not null || item.Path != member.ContainerPath ||
            item.Id != ArchiveMemberContract.ResultId(member) || item.Size != member.UncompressedSize))
            throw new ArgumentException("内部文件信息不一致，请重新扫描。");
        var partial = item.Provider is "text" or "document:segments-v1" &&
            item.Coverage == ReadCoverage.Partial && !item.CountComplete;
        var ordinaryWithSavedLayout = HasConfirmedOrdinaryLayout(item, frozen, request.LayoutRuleId);
        if (request.FindLayout && !request.CurrentSource && item.SourceHash is not null &&
                (!string.Equals(item.SourceHash, request.ExpectedSourceHash, StringComparison.OrdinalIgnoreCase) ||
                 item.Provider is not null && !DocumentRecord.CurrentFindProviderMatches(item.Provider, request.ExpectedProvider!)) ||
            !request.FindLayout && !request.CurrentRules && (item.Provider == RuleSet.NameOnlyProvider ||
                !partial && !ordinaryWithSavedLayout && (item.Coverage != ReadCoverage.Complete || !item.CountComplete) ||
                !string.Equals(item.SourceHash, request.ExpectedSourceHash, StringComparison.OrdinalIgnoreCase) ||
                item.Provider != request.ExpectedProvider))
            throw new ArgumentException("文件记录已变化，请重新选择。");
        if (request.LayoutRuleId is { } rule && !RuleIds(frozen).Contains(rule, StringComparer.Ordinal))
            throw new ArgumentException("规则不属于这次查找，请重新选择。");
        var saved = JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json);
        var identity = new HitNavigationRequest(request.JobId, request.ItemId, request.Sequence!.Value,
            request.ExpectedSourceHash!, request.ExpectedProvider!, request.LayoutRuleId, null, false, ExpectedLayoutHash: request.ExpectedLayoutHash)
            { CurrentRules = request.CurrentRules };
        const long archiveLimit = 4L * 1024 * 1024 * 1024;
        const long memberLimit = 1024L * 1024 * 1024;
        async Task<PreviewResponse> ReadAsync(ContentReadSession initial, CancellationToken cancellation)
        {
                var first = await ReadSessionAsync(initial).ConfigureAwait(false);
                if (first is not null) return first;
                if (initial is not ITextEncodingRetry { SourceStayedStable: true } failed ||
                    initial.SourceHash is not { Length: 64 } originalHash || !originalHash.All(Uri.IsHexDigit))
                    throw new IOException("文件文字编码无法确认，请重新查看。");
                await using var retry = await failed.OpenStrictGbRetryAsync(cancellation).ConfigureAwait(false)
                    ?? throw new IOException("文件文字编码无法确认，请重新查看。");
                var retried = await ReadSessionAsync(retry).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (retry.SourceChangedDuringRead || !string.Equals(originalHash, retry.SourceHash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("读取时文件内容无法确认，请重新查看。");
                if (TextRetryGuard.MayReadAsciiPrefix(initial, retry))
                {
                    await using var prefix = await failed.OpenAsciiPrefixRetryAsync(cancellation).ConfigureAwait(false)
                        ?? throw new IOException("文件文字编码无法确认，请重新查看。");
                    var prefixResult = await ReadSessionAsync(prefix).ConfigureAwait(false);
                    if (!TextRetryGuard.ConfirmAsciiPrefix(initial, prefix))
                        throw new IOException("文件文字内容无法确认，请重新查看。");
                    return prefixResult ?? throw new IOException("文件文字内容无法确认，请重新查看。");
                }
                if (retry is not ITextEncodingRetry { SourceStayedStable: true } || retry.Coverage != ReadCoverage.Complete ||
                    retry.Provider != initial.Provider)
                    throw new IOException("文件文字编码无法确认，请重新查看。");
                return retried ?? throw new IOException("文件文字内容无法确认，请重新查看。");

                async Task<PreviewResponse?> ReadSessionAsync(ContentReadSession session)
                {
                    if (session.Protected || session.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned or ReadCoverage.Excluded)
                        throw new IOException(session.Reason ?? "这个文件暂时无法读取。");
                    VerifiedLayoutExcerpt.Excerpt? excerpt = null;
                    var layoutChanged = false;
                    try { excerpt = await VerifiedLayoutExcerpt.ReadAsync(session, request, identity, frozen, cancellation,
                        !request.FindLayout && !request.CurrentSource && !request.CurrentRules && ordinaryWithSavedLayout && item.Provider == "document:segments-v1"
                            ? item.ScanLayoutIdentity![3..] : null,
                        requireUngrouped: item.ScanLayoutIdentity?.StartsWith("v1:", StringComparison.Ordinal) == true).ConfigureAwait(false); }
                    catch (PreviewLayoutChangedException) { layoutChanged = true; }
                    catch (InvalidDataException) when (session.SourceChangedDuringRead) { }
                    cancellation.ThrowIfCancellationRequested();
                    if (session.SourceChangedDuringRead) return ChangedSourcePreview(request);
                    if (session is ITextEncodingRetry { HasUndecodableUnmarkedText: true })
                        return null;
                    if (session.SourceHash is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
                        session.ContentStatusAt(0) != PreviewContentStatus.Available)
                        throw new IOException("暂时无法确认当前内容，请稍后重试。");
                    if (!string.Equals(hash, request.ExpectedSourceHash, StringComparison.OrdinalIgnoreCase))
                        return ChangedSourcePreview(request);
                    if (layoutChanged || !request.FindLayout && !request.CurrentRules && session.Coverage != item.Coverage ||
                        !string.Equals(session.Provider, request.ExpectedProvider, StringComparison.Ordinal))
                        return ChangedPreviewLayout(request);
                    var verified = excerpt ?? throw new IOException("预览内容无法确认，请重试。");
                    var available = session.ContentStatusAt(request.Offset) == PreviewContentStatus.Available;
                    if (!available && session.Provider == "text" && session.Coverage == ReadCoverage.Partial &&
                        request.Offset > 0 && verified is { Text.Length: 0, HasMore: false } && verified.Offset == request.Offset)
                        return new PreviewResponse("", request.Offset, false, false, "已到本次读取内容的末尾。", [],
                            verified.LayoutHash, ReadCoverage.Partial) { ContentStatus = PreviewContentStatus.Unavailable, PartialReadBoundary = true };
                    if (!available) throw new IOException("暂时无法确认当前内容，请稍后重试。");
                    var reason = session.Reason;
                    if (reason is { Length: > 1024 } || reason is not null && !PreviewLayoutContract.WellFormed(reason))
                        reason = session.Coverage == ReadCoverage.Partial ? "仅显示已读取的内容。" : null;
                    return new PreviewResponse(verified.Text, verified.Offset, verified.HasMore, false, reason, [],
                        verified.LayoutHash, session.Coverage) { ContentStatus = session.ContentStatusAt(verified.Offset) };
                }
        }
        PreviewResponse result;
        if (member is not null)
        {
            if (reader is not IArchiveContentReader archives) throw new NotSupportedException("当前读取组件暂不支持压缩包内文件预览。");
            var results = await archives.ReadArchiveMemberContentAsync([member], archiveLimit, memberLimit, memberLimit,
                ResultContentReadOptions.From(frozen, item), (actual, session, cancellation) =>
                {
                    RequireArchiveMember(member, actual);
                    return ReadAsync(session, cancellation);
                }, token).ConfigureAwait(false);
            if (results is not [{ } response] || response.Member != member || response.Failure is not null || response.Value is null)
                throw new IOException("压缩包内文件无法读取，请检查后重试。");
            result = response.Value;
        }
        else
        {
            if (reader is not IMailAttachmentContentReader attachments) throw new NotSupportedException("当前读取组件暂不支持邮件附件预览。");
            const long limit = 128L * 1024 * 1024;
            result = await attachments.ReadMailAttachmentContentAsync(mail!, limit, limit, ResultContentReadOptions.From(frozen, item), ReadAsync, token).ConfigureAwait(false);
        }
        var latest = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
        if (!saved.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latest, Protocol.Json)) ||
            !JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(GetJob(request.JobId, token).Request, Protocol.Json)))
            throw new ArgumentException("查找记录已变化，请重新选择。");
        PreviewLayoutContract.Validate(result, request);
        token.ThrowIfCancellationRequested();
        return result;
    }
}
