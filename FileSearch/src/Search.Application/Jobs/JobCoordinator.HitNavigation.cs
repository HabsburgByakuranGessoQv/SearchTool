using Search.Contracts;
using Search.Engine;
using System.Buffers.Binary;
using System.Text.Json;

namespace Search.Application;

// Independent draft only. Requires the adjacent CompiledRuleMatcher draft and engine contexts.
public sealed partial class JobCoordinator
{
    public async Task<HitNavigationResponse> NavigateHitsAsync(HitNavigationRequest request, CancellationToken token = default)
    {
        HitNavigationContract.Validate(request);
        token.ThrowIfCancellationRequested();
        var firstAttempt = new AnchorAttempt(null);
        var first = await NavigateHitsCoreAsync(request, firstAttempt, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (firstAttempt.Pending is not { } replay) return first;
        token.ThrowIfCancellationRequested();
        var secondAttempt = new AnchorAttempt(replay);
        var again = request with { ExpectedSourceHash = first.SourceHash, ExpectedProvider = first.Provider,
            ExpectedLayoutHash = first.LayoutHash };
        var second = await NavigateHitsCoreAsync(again, secondAttempt, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (secondAttempt.Pending is not null) throw new IOException("暂时无法确认原位置，请重新检查。");
        return second;
    }

    private sealed class AnchorAttempt(AlternativeAnchorReplay? replay)
    {
        internal AlternativeAnchorReplay? Replay { get; } = replay;
        internal AlternativeAnchorReplay? Pending { get; set; }
    }

    // The sink holds provisional evidence and must discard it on any exception or cancellation.
    internal async Task StreamHistoricalEvidenceAsync(HitNavigationRequest request, Action reset,
        Action<long, int, ulong, string, int, string?> observe, CancellationToken token,
        Action<HitNavigationLocation, string[]>? observeGrouped = null, Action<ReadOnlyMemory<char>>? observeSource = null,
        Action<IReadOnlyList<ContentRange>>? observeRanges = null,
        Action<long, int, ConfiguredMatchTerm, ulong, string, int>? observeTerms = null)
    {
        HitNavigationContract.Validate(request);
        ArgumentNullException.ThrowIfNull(reset); ArgumentNullException.ThrowIfNull(observe);
        if (request.CurrentRules || request.RuleId is not null || request.Cursor is not null || request.Anchor is not null || request.Backward)
            throw new ArgumentException("报告范围无效，请重新选择。");
        await NavigateHitsCoreAsync(request, new AnchorAttempt(null), token, new(reset, observe, observeGrouped, observeSource, observeRanges, observeTerms)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

    private sealed record EvidenceAttempt(Action Reset, Action<long, int, ulong, string, int, string?> Observe,
        Action<HitNavigationLocation, string[]>? ObserveGrouped, Action<ReadOnlyMemory<char>>? ObserveSource,
        Action<IReadOnlyList<ContentRange>>? ObserveRanges,
        Action<long, int, ConfiguredMatchTerm, ulong, string, int>? ObserveTerms);

    private async Task<HitNavigationResponse> NavigateHitsCoreAsync(HitNavigationRequest request, AnchorAttempt attempt, CancellationToken token,
        EvidenceAttempt? evidence = null)
    {
        if (request.CurrentRules) return await NavigateCurrentRulesAsync(request, attempt, token).ConfigureAwait(false);
        var frozen = RequestSnapshot.Copy(GetJob(request.JobId, token).Request);
        var item = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new KeyNotFoundException("记录不存在，请重新选择文件。");
        if (item.DeferredSearch is not null) throw new ArgumentException("请先完成这个文件的内容统计。");
        if (item.ArchiveMember is null && item.MailAttachment is null) RequireCompleteObservation(item);
        if (item.Sequence != request.Sequence || item.Id != request.ItemId || item.JobId != request.JobId)
            throw new InvalidDataException("文件记录已变化，请重新选择。");
        // Partial document offsets describe only the extraction, never uninspected content.
        var documentPartial = item.Provider == "document:segments-v1" &&
            item.Coverage == ReadCoverage.Partial && !item.CountComplete;
        var textPartial = item.Provider == "text" && item.Coverage == ReadCoverage.Partial && !item.CountComplete;
        var ordinaryWithSavedLayout = HasConfirmedOrdinaryLayout(item, frozen, request.RuleId);
        var groupedPartial = documentPartial && item.ScanLayoutIdentity?.StartsWith("v2:", StringComparison.Ordinal) == true;
        if (evidence is not null && !groupedPartial && !textPartial && (item.Coverage != ReadCoverage.Complete || !item.CountComplete))
            throw new ArgumentException("文件内容或命中次数尚未完整，请重新检查。");
        if (item.IsDirectory || item.Provider is FileHashContract.Provider or RuleSet.NameOnlyProvider ||
            !documentPartial && !textPartial && !ordinaryWithSavedLayout && (item.Coverage != ReadCoverage.Complete || !item.CountComplete))
            throw new ArgumentException(item.Reason ?? "这条记录没有可核对的正文位置，请重新检查。");
        if (item.SourceHash is not { Length: 64 } savedHash || !savedHash.All(Uri.IsHexDigit) ||
            !string.Equals(savedHash, request.ExpectedSourceHash, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(item.Provider, request.ExpectedProvider, StringComparison.Ordinal))
            throw new ArgumentException("文件记录已变化，请重新选择。");

        var ids = RuleIds(frozen);
        int? requestedRoot = null;
        if (request.RuleId is { } ruleId)
        {
            var index = Array.FindIndex(ids, id => string.Equals(id, ruleId, StringComparison.Ordinal));
            if (index < 0) throw new ArgumentException("规则不属于这次查找，请重新选择。");
            requestedRoot = index;
        }
        var matcher = RequestSnapshot.Create(frozen, token).Matcher
            ?? throw new ArgumentException("这次查找没有正文条件。");
        var context = item.ArchiveMember is { } member ? matcher.PrepareArchiveMember(member, token) :
            item.MailAttachment is { } mailMember ? matcher.PrepareMailAttachment(mailMember, token) : matcher.Prepare(item.Path, token);
        if (!matcher.NeedsBody(context)) throw new ArgumentException("这条记录没有适用的正文条件。");
        if (item.ArchiveMember is { } reference)
        {
            var archive = ArchiveMemberContract.Copy(reference);
            if (item.Path != archive.ContainerPath || item.Size != archive.UncompressedSize ||
                item.Id != ArchiveMemberContract.ResultId(archive))
                throw new ArgumentException("压缩包成员信息不一致，请重新扫描。");
            if (reader is not IArchiveContentReader archives)
                throw new NotSupportedException("当前读取组件暂不支持压缩包内文件。");
            var original = JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json);
            const long archiveLimit = 4L * 1024 * 1024 * 1024;
            const long memberLimit = 1024L * 1024 * 1024;
            var results = await archives.ReadArchiveMemberContentAsync([archive], archiveLimit, memberLimit, memberLimit,
                ResultContentReadOptions.From(frozen, item), (actual, archiveSource, cancellation) =>
                {
                    RequireArchiveMember(archive, actual);
                    return NavigateHistoricalSessionAsync(request, frozen, item, savedHash, ids, requestedRoot, matcher, context,
                        archiveSource, textPartial, attempt, cancellation, evidence);
                }, token).ConfigureAwait(false);
            if (results is not [{ } result] || result.Member != archive || result.Failure is not null || result.Value is null)
                throw new IOException("压缩包内文件无法读取，请检查后重试。");
            var latestArchive = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
                ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
            if (!original.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latestArchive, Protocol.Json)) ||
                !JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(GetJob(request.JobId, token).Request, Protocol.Json)))
                throw new ArgumentException("查找记录已变化，请重新选择。");
            token.ThrowIfCancellationRequested();
            return result.Value;
        }

        if (item.MailAttachment is not null)
        {
            var mail = MailAttachmentContract.CopyResult(item);
            if (reader is not IMailAttachmentContentReader attachments)
                throw new NotSupportedException("当前读取组件暂不支持邮件附件。");
            var original = JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json);
            const long limit = 128L * 1024 * 1024;
            var result = await attachments.ReadMailAttachmentContentAsync(mail, limit, limit, ResultContentReadOptions.From(frozen, item),
                (source, cancellation) => NavigateHistoricalSessionAsync(request, frozen, item, savedHash, ids, requestedRoot,
                    matcher, context, source, textPartial, attempt, cancellation, evidence), token).ConfigureAwait(false);
            var latestMail = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
                ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
            if (!original.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latestMail, Protocol.Json)) ||
                !JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(GetJob(request.JobId, token).Request, Protocol.Json)))
                throw new ArgumentException("查找记录已变化，请重新选择。");
            token.ThrowIfCancellationRequested();
            return result;
        }

        var originalItem = JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json);
        HitNavigationResponse ordinaryResult;
        await using (var source = await reader.OpenAsync(item.Path, ResultContentReadOptions.From(frozen, item), token).ConfigureAwait(false))
            ordinaryResult = await NavigateHistoricalSessionAsync(request, frozen, item, savedHash, ids, requestedRoot, matcher, context,
                source, textPartial, attempt, token, evidence).ConfigureAwait(false);
        var latestItem = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
        if (!originalItem.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latestItem, Protocol.Json)) ||
            !JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(GetJob(request.JobId, token).Request, Protocol.Json)))
            throw new ArgumentException("查找记录已变化，请重新选择。");
        token.ThrowIfCancellationRequested();
        return ordinaryResult;
    }

    private static bool HasConfirmedOrdinaryRule(ResultItem item, ScanRequest frozen, string? selected)
    {
        RuleCondition? ConditionFor(string id) => id.Length == 0 ? frozen.Content :
            frozen.SelectedRules.FirstOrDefault(rule => rule.Id == id && !rule.NameOnly)?.Condition;
        return selected is not null && ConditionFor(selected) is { Type: not ConditionType.LegacyMatchedRows } &&
            item.RuleResults.Any(rule => rule.RuleId == selected && rule.CountComplete && rule.MatchCount > 0) &&
            item.RuleResults.Any(rule => !rule.CountComplete && ConditionFor(rule.RuleId)?.Type == ConditionType.LegacyMatchedRows);
    }

    private static bool HasConfirmedOrdinaryLayout(ResultItem item, ScanRequest frozen, string? selected) =>
        item.Coverage == ReadCoverage.Complete && !item.CountComplete &&
        (item.Provider == "text" || item.Provider == "document:segments-v1" &&
            item.ScanLayoutIdentity is { Length: 67 } identity && identity.AsSpan(3).ToArray().All(Uri.IsHexDigit) &&
            (identity.StartsWith("v2:", StringComparison.Ordinal) || identity.StartsWith("v1:", StringComparison.Ordinal) &&
                item.Extension is not (".xlsx" or ".xlsm" or ".xltx" or ".xltm" or ".xls" or ".xlt" or ".ods"))) &&
        HasConfirmedOrdinaryRule(item, frozen, selected);

    private static bool HasUnconfirmedLegacyRule(ResultItem item, ScanRequest frozen) => item.RuleResults.Any(result =>
        !result.CountComplete && (result.RuleId.Length == 0 ? frozen.Content :
            frozen.SelectedRules.FirstOrDefault(rule => rule.Id == result.RuleId && !rule.NameOnly)?.Condition)?.Type == ConditionType.LegacyMatchedRows);

    private async Task<HitNavigationResponse> NavigateHistoricalSessionAsync(HitNavigationRequest request, ScanRequest frozen,
        ResultItem item, string savedHash, string[] ids, int? requestedRoot, CompiledRuleMatcher matcher, RuleMatchContext context,
        ContentReadSession source, bool textPartial, AnchorAttempt attempt, CancellationToken token, EvidenceAttempt? evidence)
    {
        if (source.Protected || source.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned or ReadCoverage.Excluded)
            throw new ArgumentException(source.Reason ?? "这个文件暂时无法读取。");
        var before = item.ArchiveMember is null && item.MailAttachment is null ? Metadata(item.Path) : (item.Size, item.Modified);
        if (before.Size != item.Size || before.Modified != item.Modified)
            throw new ArgumentException("文件已变化，请重新检查。");
        var boundary = request.Cursor is { } cursor ? new NavigationCursor(cursor.Offset, cursor.Length) : (NavigationCursor?)null;
        if (item.ScanLayoutIdentity?.StartsWith("v2:", StringComparison.Ordinal) == true)
            return await NavigateHistoricalGroupedAsync(request, frozen, item, savedHash, ids, requestedRoot,
                matcher, context, source, before, boundary, attempt, token, evidence).ConfigureAwait(false);
        if (source.Provider == "document:segments-v1" && source.Coverage == ReadCoverage.Complete && source.AlternativeGroups.Count != 0)
            throw new ArgumentException("这条记录的合并位置无法确认，请重新扫描。");
        if (request.Anchor is not null) throw new ArgumentException("这个结果暂不支持定位合并位置。");
        using var partialOffsets = evidence is not null && textPartial ? LineEvidenceScratch.Open() : null;
        void ResetEvidence()
        {
            if (partialOffsets is not null) { partialOffsets.SetLength(0); partialOffsets.Position = 0; }
            evidence!.Reset();
        }
        void ObserveEvidence(long offset, int length, ulong roots, string block, int start, ContentReadSession observedSession)
        {
            if (partialOffsets is not null)
            {
                Span<byte> pair = stackalloc byte[12];
                BinaryPrimitives.WriteInt64LittleEndian(pair, offset);
                BinaryPrimitives.WriteInt32LittleEndian(pair[8..], length);
                partialOffsets.Write(pair);
            }
            if (observedSession.Provider == "document:segments-v1")
            {
                var range = FindContentRange(observedSession.MatchRanges, offset, length);
                var blockOffset = offset - start;
                var first = (int)Math.Max(0, range.Offset - blockOffset);
                var end = (int)Math.Min(block.Length, range.Offset + range.Length - blockOffset);
                if (first > start || end < start + length) throw new InvalidDataException("匹配内容范围无法确认。");
                block = block[first..end]; start -= first;
            }
            evidence!.Observe(offset, length, roots, block, start, HitLabel(observedSession.DescribeOffset(offset)));
        }
        await using var navigation = await ReadNavigationAsync(source, matcher, context, boundary, request, requestedRoot, false, token,
            preserveUnconfirmedLegacy: HasConfirmedOrdinaryLayout(item, frozen, request.RuleId),
            resetEvidence: evidence is null ? null : ResetEvidence, observeEvidence: evidence is null ? null : ObserveEvidence,
            observeSource: evidence?.ObserveSource, observeRanges: evidence?.ObserveRanges, observeTerms: evidence?.ObserveTerms).ConfigureAwait(false);
        var session = navigation.Session;
        var ranges = navigation.Ranges;
        var layoutReader = navigation.Layout;
        var page = navigation.Page;
        var after = item.ArchiveMember is null && item.MailAttachment is null ? Metadata(item.Path) : before;
        if (before != after || session.Protected || session.Coverage != item.Coverage ||
            page.Evaluation.CountComplete != item.CountComplete)
            throw new ArgumentException("文件读取范围或内容已变化，请重新检查。");
        if (session.SourceHash is not { Length: 64 } currentHash || !currentHash.All(Uri.IsHexDigit))
            throw new IOException("暂时无法确认文件内容，请稍后重试。");
        if (!string.Equals(savedHash, currentHash, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(item.Provider, session.Provider, StringComparison.Ordinal))
            throw new ArgumentException("文件内容或读取方式已变化，请重新检查。");
        if (textPartial && (session.ContentStatusAt(0) != PreviewContentStatus.Available ||
            page.Page.Any(hit => session.ContentStatusAt(hit.Offset) != PreviewContentStatus.Available)))
            throw new IOException("暂时无法确认已读取的内容，请稍后重试。");
        if (partialOffsets is not null)
        {
            partialOffsets.Position = 0;
            var pair = new byte[12];
            while (partialOffsets.Position < partialOffsets.Length)
            {
                token.ThrowIfCancellationRequested();
                await partialOffsets.ReadExactlyAsync(pair, token).ConfigureAwait(false);
                var offset = BinaryPrimitives.ReadInt64LittleEndian(pair);
                var length = BinaryPrimitives.ReadInt32LittleEndian(pair.AsSpan(8));
                if (offset < 0 || length <= 0 || offset > long.MaxValue - length ||
                    session.ContentStatusAt(offset) != PreviewContentStatus.Available ||
                    session.ContentStatusAt(offset + length - 1) != PreviewContentStatus.Available)
                    throw new IOException("暂时无法确认已读取的内容，请稍后重试。");
            }
        }
        if (!MatchesStoredRules(item, page.Evaluation, ids) ||
            (item.MetadataMatches?.Sources ?? Search.Contracts.MatchSource.None) != (Search.Contracts.MatchSource)(int)page.Evaluation.MetadataSources ||
            page.Page.Count != page.Contexts.Count)
            throw new InvalidDataException("读取结果与原记录不一致，请重新检查。");
        var layoutHash = layoutReader.Finish(session, ranges, request, frozen, token);
        if (request.ExpectedLayoutHash is { } expectedLayout &&
            !string.Equals(expectedLayout, layoutHash, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("本次读取的文本布局已变化，请重新从头查看。");

        var locations = page.Page.Select((hit, index) => new HitNavigationLocation(hit.Offset, hit.Length, hit.Word,
            HitLabel(session.DescribeOffset(hit.Offset)), hit.RuleIndexes.Select(root => ids[root]).ToArray(),
            page.Contexts[index].Offset, page.Contexts[index].Text)).ToArray();
        token.ThrowIfCancellationRequested();
        // A recheck may append a newer observation; the exact original must still exist and match.
        var latest = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
        if (latest.DeferredSearch is not null) throw new ArgumentException("请先完成这个文件的内容统计。");
        if (latest.ArchiveMember is null && latest.MailAttachment is null) RequireCompleteObservation(latest);
        if ((item.ArchiveMember is not null || item.MailAttachment is not null) && !JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latest, Protocol.Json)) ||
            latest.Sequence != item.Sequence || latest.Path != item.Path || latest.Size != item.Size || latest.Modified != item.Modified ||
            latest.Coverage != item.Coverage || latest.ScanLayoutIdentity != item.ScanLayoutIdentity || latest.SelectedContentSource != item.SelectedContentSource || !string.Equals(latest.SourceHash, savedHash, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(latest.Provider, item.Provider, StringComparison.Ordinal) || !MatchesStoredRules(latest, page.Evaluation, ids))
            throw new ArgumentException("文件记录已变化，请重新选择。");
        var latestRequest = RequestSnapshot.Copy(GetJob(request.JobId, token).Request);
        if (!JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latestRequest, Protocol.Json)))
            throw new ArgumentException("查找条件已变化，请重新选择。");
        var comparison = item.ScanLayoutIdentity is { Length: 67 } identity &&
            identity.StartsWith("v1:", StringComparison.Ordinal) && identity.AsSpan(3).ToArray().All(Uri.IsHexDigit)
            ? string.Equals(identity[3..], layoutReader.IntrinsicHash, StringComparison.OrdinalIgnoreCase)
                ? ScanLayoutComparison.Same : ScanLayoutComparison.Different
            : ScanLayoutComparison.Unknown;
        if (item.Provider == "document:segments-v1" && !item.CountComplete && comparison != ScanLayoutComparison.Same)
            throw new IOException("文件读取布局无法确认，请重新检查。");
        if (evidence is not null && comparison == ScanLayoutComparison.Different)
            throw new InvalidDataException("文件读取布局已变化，请重新检查。");
        var response = new HitNavigationResponse(AttachContentRanges(locations, session.Provider, ranges), page.EligibleCount, page.HasPrevious, page.HasNext,
            currentHash, session.Provider, session.Coverage, layoutHash) { ScanLayoutComparison = comparison, FirstOrdinal = page.FirstOrdinal };
        if (evidence is null) HitNavigationContract.Validate(response, request);
        token.ThrowIfCancellationRequested();
        return response;
    }

    private async Task<HitNavigationResponse> NavigateHistoricalGroupedAsync(HitNavigationRequest request, ScanRequest frozen,
        ResultItem item, string savedHash, string[] ids, int? root, CompiledRuleMatcher matcher, RuleMatchContext context,
        ContentReadSession session, (long Size, DateTimeOffset Modified) before, NavigationCursor? boundary, AnchorAttempt attempt,
        CancellationToken token, EvidenceAttempt? evidence)
    {
        if (session.Provider != "document:segments-v1" || session.AlternativeGroups.Count == 0 && !session.AlternativeGroupsConfirmed)
            throw new InvalidDataException("读取结果与原记录不一致，请重新检查。");
        var ranges = session.MatchRanges.ToArray();
        using var layout = new NavigationLayoutReader(session.Reader, evidence?.ObserveSource);
        var allowed = AllowedOccurrences(ranges) ?? throw new InvalidDataException("文档内容范围无法确认。");
        AlternativeDocumentResult read;
        try
        {
            if (evidence is not null && evidence.ObserveGrouped is null) throw new NotSupportedException("此文档需要使用合并位置读取。");
            evidence?.Reset();
            evidence?.ObserveRanges?.Invoke(ranges);
            read = await AlternativeDocumentRead.ReadAsync(session, layout, matcher, context, ids, root, boundary,
                request.Backward, request.PageSize, 32768, 16384, 250000, allowed,
                offset => HitLabel(session.DescribeOffset(offset)), token,
                anchor: attempt.Replay is null && request.Anchor is { } target ? new(target.Offset, target.Length) : null,
                replay: attempt.Replay, onLocation: evidence is null ? null : hit =>
                {
                    if (session.ContentStatusAt(hit.Offset) != PreviewContentStatus.Available ||
                        hit.Alternative is { } alt && session.ContentStatusAt(alt.Offset) != PreviewContentStatus.Available)
                        throw new InvalidDataException("报告位置的内容无法确认。");
                    evidence.ObserveGrouped!(AttachContentRange(hit, ranges), ids);
                }, observeTerms: evidence?.ObserveTerms,
                preserveUnconfirmedLegacy: evidence is null && HasConfirmedOrdinaryLayout(item, frozen, request.RuleId),
                resetExternalEvidence: evidence is null ? null : () => { evidence.Reset(); evidence.ObserveRanges?.Invoke(ranges); },
                replaySource: evidence?.ObserveSource, requireExplanation: false).ConfigureAwait(false);
        }
        catch (AlternativeCapacityException)
        {
            throw new IOException("此文件的匹配位置过多或较复杂，暂时无法查看原检查位置。可打开文件查看原文，或减少查找词后重新查找。");
        }
        var evaluation = read.Physical with
        {
            Count = read.Logical.Total,
            Rules = read.Physical.Rules.Select((rule, index) => rule with { Count = read.Logical.Rules[index] }).ToArray()
        };
        if (session.Protected || session.SourceChangedDuringRead || item.ArchiveMember is null && item.MailAttachment is null && before != Metadata(item.Path) ||
            session.Coverage != item.Coverage || evaluation.CountComplete != item.CountComplete ||
            session.Provider != item.Provider || !string.Equals(session.SourceHash, savedHash, StringComparison.OrdinalIgnoreCase) ||
            session.ContentStatusAt(0) != PreviewContentStatus.Available ||
            read.Page.Locations.Any(hit => session.ContentStatusAt(hit.Offset) != PreviewContentStatus.Available ||
                hit.Alternative is { } other && session.ContentStatusAt(other.Offset) != PreviewContentStatus.Available) ||
            !MatchesStoredRules(item, evaluation, ids, requireExplanations: !read.ConfirmedPartialLines) ||
            (item.MetadataMatches?.Sources ?? Search.Contracts.MatchSource.None) != (Search.Contracts.MatchSource)(int)evaluation.MetadataSources)
            throw new InvalidDataException("读取结果与原记录不一致，请重新检查。");
        var layoutHash = layout.Finish(session, ranges, request, frozen, token);
        if (request.ExpectedLayoutHash is { } expected && !string.Equals(expected, layoutHash, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("本次读取的文本布局已变化，请重新从头查看。");
        var latest = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
        if (latest.ArchiveMember is null && latest.MailAttachment is null) RequireCompleteObservation(latest);
        if ((item.ArchiveMember is not null || item.MailAttachment is not null) && !JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latest, Protocol.Json)) ||
            latest.DeferredSearch is not null || latest.Sequence != item.Sequence || latest.Path != item.Path ||
            latest.Size != item.Size || latest.Modified != item.Modified || latest.Coverage != item.Coverage ||
            latest.ScanLayoutIdentity != item.ScanLayoutIdentity || latest.SelectedContentSource != item.SelectedContentSource || !string.Equals(latest.SourceHash, savedHash, StringComparison.OrdinalIgnoreCase) ||
            latest.Provider != item.Provider || !MatchesStoredRules(latest, evaluation, ids, requireExplanations: !read.ConfirmedPartialLines) ||
            !JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(GetJob(request.JobId, token).Request, Protocol.Json)))
            throw new ArgumentException("文件记录已变化，请重新选择。");
        var identity = item.ScanLayoutIdentity!;
        var comparison = identity.Length == 67 && identity.AsSpan(3).ToArray().All(Uri.IsHexDigit)
            ? string.Equals(identity[3..], layout.IntrinsicHash, StringComparison.OrdinalIgnoreCase)
                ? ScanLayoutComparison.Same : ScanLayoutComparison.Different
            : ScanLayoutComparison.Unknown;
        if (!item.CountComplete && comparison != ScanLayoutComparison.Same)
            throw new IOException("文件读取布局无法确认，请重新检查。");
        if (evidence is not null && comparison == ScanLayoutComparison.Different)
            throw new InvalidDataException("文件读取布局已变化，请重新检查。");
        var response = new HitNavigationResponse(AttachContentRanges(read.Page.Locations, session.Provider, ranges), read.Page.EligibleCount, read.Page.HasPrevious,
            read.Page.HasNext, savedHash, session.Provider, session.Coverage, layoutHash)
        { ScanLayoutComparison = comparison, AlternativeGrouping = true, FirstOrdinal = read.Page.FirstOrdinal,
            ResolvedAnchor = read.ResolvedAnchor is { } resolved ? new(resolved.Offset, resolved.Length) : null };
        HitNavigationContract.Validate(response, request);
        attempt.Pending = read.AnchorReplay;
        token.ThrowIfCancellationRequested();
        return response;
    }

    // Current matches are ephemeral and never become historical scan evidence.
    private async Task<HitNavigationResponse> NavigateCurrentRulesAsync(HitNavigationRequest request, AnchorAttempt attempt, CancellationToken token)
    {
        var frozen = RequestSnapshot.Copy(GetJob(request.JobId, token).Request);
        var item = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new KeyNotFoundException("记录不存在，请重新选择文件。");
        if (item.IsDirectory || item.Coverage == ReadCoverage.Excluded || item.Provider == FileHashContract.Provider ||
            item.JobId != request.JobId || item.Id != request.ItemId || item.Sequence != request.Sequence)
            throw new ArgumentException("这个结果没有可查找的正文。");
        var localPath = item.Path;
        if (item.ArchiveMember is null && item.MailAttachment is null)
        {
            if (reader is not ILocalContentPathGuard guard)
                throw new NotSupportedException("当前读取组件无法确认本机文件位置。");
            localPath = guard.ValidateLocalPath(item.Path);
        }
        token.ThrowIfCancellationRequested();
        var original = JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json);
        var ids = RuleIds(frozen);
        int? requestedRoot = null;
        if (request.RuleId is { } rule)
        {
            var index = Array.FindIndex(ids, id => string.Equals(id, rule, StringComparison.Ordinal));
            if (index < 0) throw new ArgumentException("规则不属于这次查找，请重新选择。");
            requestedRoot = index;
        }
        var matcher = RequestSnapshot.Create(frozen, token).Matcher
            ?? throw new ArgumentException("这次查找没有正文条件。");
        var context = item.ArchiveMember is { } member ? matcher.PrepareArchiveMember(member, token) :
            item.MailAttachment is { } mailMember ? matcher.PrepareMailAttachment(mailMember, token) : matcher.Prepare(localPath, token);
        var needsBody = matcher.NeedsBody(context);
        var textOptions = ResultContentReadOptions.From(frozen, item);
        if (item.ArchiveMember is { } reference)
        {
            var archive = ArchiveMemberContract.Copy(reference);
            if (item.Path != archive.ContainerPath || item.Size != archive.UncompressedSize ||
                item.Id != ArchiveMemberContract.ResultId(archive))
                throw new ArgumentException("压缩包成员信息不一致，请重新扫描。");
            if (reader is not IArchiveContentReader archives)
                throw new NotSupportedException("当前读取组件暂不支持压缩包内文件。");
            const long archiveLimit = 4L * 1024 * 1024 * 1024;
            const long memberLimit = 1024L * 1024 * 1024;
            var results = await archives.ReadArchiveMemberContentAsync([archive], archiveLimit, memberLimit, memberLimit,
                textOptions, (actual, archiveSource, cancellation) =>
                {
                    RequireArchiveMember(archive, actual);
                    return NavigateCurrentSessionAsync(request, frozen, item, original, ids,
                        requestedRoot, matcher, context, needsBody, localPath, textOptions, archiveSource, true, attempt, cancellation);
                }, token).ConfigureAwait(false);
            if (results is not [{ } result] || result.Member != archive || result.Failure is not null || result.Value is null)
                throw new IOException("压缩包内文件无法读取，请检查后重试。");
            var latestArchive = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
                ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
            if (!original.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latestArchive, Protocol.Json)) ||
                !JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(GetJob(request.JobId, token).Request, Protocol.Json)))
                throw new ArgumentException("查找记录已变化，请重新选择。");
            token.ThrowIfCancellationRequested();
            return result.Value;
        }
        if (item.MailAttachment is not null)
        {
            var mail = MailAttachmentContract.CopyResult(item);
            if (reader is not IMailAttachmentContentReader attachments)
                throw new NotSupportedException("当前读取组件暂不支持邮件附件。");
            const long limit = 128L * 1024 * 1024;
            var result = await attachments.ReadMailAttachmentContentAsync(mail, limit, limit, textOptions,
                (source, cancellation) => NavigateCurrentSessionAsync(request, frozen, item, original, ids, requestedRoot,
                    matcher, context, needsBody, localPath, textOptions, source, true, attempt, cancellation), token).ConfigureAwait(false);
            var latestMail = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
                ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
            if (!original.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latestMail, Protocol.Json)) ||
                !JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(GetJob(request.JobId, token).Request, Protocol.Json)))
                throw new ArgumentException("查找记录已变化，请重新选择。");
            token.ThrowIfCancellationRequested();
            return result;
        }
        var source = await reader.OpenAsync(localPath, textOptions, token).ConfigureAwait(false);
        return await NavigateCurrentSessionAsync(request, frozen, item, original, ids, requestedRoot, matcher, context,
            needsBody, localPath, textOptions, source, false, attempt, token).ConfigureAwait(false);
    }

    private async Task<HitNavigationResponse> NavigateCurrentSessionAsync(HitNavigationRequest request, ScanRequest frozen,
        ResultItem item, byte[] original, string[] ids, int? requestedRoot, CompiledRuleMatcher matcher, RuleMatchContext context,
        bool needsBody, string localPath, TextReadOptions textOptions, ContentReadSession? source, bool borrowed, AnchorAttempt attempt, CancellationToken token)
    {
        try
        {
        if (source is null) throw new IOException("读取组件未返回文件内容，请稍后重试。");
        if (source.Protected || source.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned or ReadCoverage.Excluded)
            throw new IOException(source.Reason ?? "这个文件暂时无法读取。");
        var before = item.ArchiveMember is null && item.MailAttachment is null ? Metadata(localPath) : (item.Size, item.Modified);
        var boundary = request.Cursor is { } cursor ? new NavigationCursor(cursor.Offset, cursor.Length) : (NavigationCursor?)null;
        var alternativeFallback = needsBody && source.Provider == "document:segments-v1" &&
            source.AlternativeGroups.Count == 0 && !source.AlternativeGroupsConfirmed &&
            item.Extension is (".xlsx" or ".xlsm" or ".xltx" or ".xltm" or ".xls" or ".xlt" or ".ods");
        if (needsBody && source.Provider == "document:segments-v1" &&
            (source.AlternativeGroups.Count != 0 || source.AlternativeGroupsConfirmed))
        {
            try
            {
                return await NavigateCurrentGroupedAsync(request, frozen, item, original, ids, requestedRoot,
                    matcher, context, source, before, boundary, attempt, token).ConfigureAwait(false);
            }
            catch (AlternativeCapacityException)
            {
                token.ThrowIfCancellationRequested();
                if (request.Anchor is not null) throw new IOException("此文件的匹配位置过于复杂，暂时无法定位原位置。");
                if (borrowed) throw new IOException("此文件的匹配位置过多或较复杂，暂时无法查看位置。可打开文件查看原文，或减少查找词后重新查找。");
                var firstHash = source.SourceHash;
                if (source.SourceChangedDuringRead || before != Metadata(localPath) ||
                    firstHash is not { Length: 64 } || !firstHash.All(Uri.IsHexDigit) ||
                    request.ExpectedSourceHash is { } initialExpected && !string.Equals(initialExpected, firstHash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("文件内容已变化，请重新查找。");
                var finishedSource = source; source = null;
                await finishedSource.DisposeAsync().ConfigureAwait(false);
                source = await reader.OpenAsync(localPath, textOptions, token).ConfigureAwait(false)
                    ?? throw new IOException("读取组件未返回文件内容，请稍后重试。");
                if (source.Protected || source.SourceChangedDuringRead || source.Provider != "document:segments-v1" ||
                    !string.Equals(source.SourceHash, firstHash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("文件内容已变化，请重新查找。");
                alternativeFallback = true;
            }
        }
        if (request.Anchor is not null) throw new IOException("这个结果暂不支持定位合并位置。");
        await using var navigation = await ReadNavigationAsync(source, matcher, context, boundary, request, requestedRoot, !needsBody, token).ConfigureAwait(false);
        var session = navigation.Session;
        var ranges = navigation.Ranges;
        var layoutReader = navigation.Layout;
        var page = navigation.Page;
        if (item.ArchiveMember is null && item.MailAttachment is null && before != Metadata(localPath)) throw new IOException("文件内容已变化，请重新查找。");
        if (session.SourceHash is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit))
            throw new IOException("暂时无法确认当前内容，请稍后重试。");
        if (request.ExpectedSourceHash is { } expected &&
            (!string.Equals(expected, hash, StringComparison.OrdinalIgnoreCase) || request.ExpectedProvider != session.Provider))
            throw new IOException("文件内容已变化，请重新查找。");
        var ordinarySource = session.Provider == "text" || session.Provider == "document:segments-v1" &&
            !alternativeFallback && session.AlternativeGroups.Count == 0 && !session.AlternativeGroupsConfirmed &&
            item.Extension is not (".xlsx" or ".xlsm" or ".xltx" or ".xltm" or ".xls" or ".xlt" or ".ods");
        var selectedCompleteOrdinary = ordinarySource && session.Coverage == ReadCoverage.Complete &&
            requestedRoot is { } selected && selected < page.Evaluation.Rules.Count &&
            page.Evaluation.Rules[selected].CountComplete && matcher.HasIncompleteLegacyCounts(page.Evaluation);
        if (session.Protected || session.Coverage is not (ReadCoverage.Complete or ReadCoverage.Partial) ||
            needsBody && page.Evaluation.CountComplete != (session.Coverage == ReadCoverage.Complete) && !selectedCompleteOrdinary ||
            session.ContentStatusAt(0) != PreviewContentStatus.Available ||
            page.Page.Any(hit => session.ContentStatusAt(hit.Offset) != PreviewContentStatus.Available) ||
            session.Provider is not ("text" or "document:segments-v1") || page.Page.Count != page.Contexts.Count ||
            page.Evaluation.Rules.Count != ids.Length)
            throw new IOException("暂时无法确认当前内容，请稍后重试。");
        var layout = layoutReader.Finish(session, ranges, request, frozen, token);
        if (request.ExpectedLayoutHash is { } previous && !string.Equals(previous, layout, StringComparison.OrdinalIgnoreCase))
            throw new IOException("读取结果已变化，请重新查找。");
        var locations = page.Page.Select((hit, index) => new HitNavigationLocation(hit.Offset, hit.Length, hit.Word,
            HitLabel(session.DescribeOffset(hit.Offset)), hit.RuleIndexes.Select(root => ids[root]).ToArray(),
            page.Contexts[index].Offset, page.Contexts[index].Text)).ToArray();
        var latest = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
        if (!original.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latest, Protocol.Json)) ||
            !JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(GetJob(request.JobId, token).Request, Protocol.Json)))
            throw new ArgumentException("查找记录已变化，请重新选择。");
        // Pagination counts physical positions; unconfirmed cell totals must remain unknown.
        var countEvaluation = alternativeFallback ? AlternativeCountSafety.WithholdPositiveCounts(page.Evaluation) : page.Evaluation;
        var response = new HitNavigationResponse(AttachContentRanges(locations, session.Provider, ranges), page.EligibleCount, page.HasPrevious, page.HasNext,
            hash, session.Provider, session.Coverage, layout)
        {
            ScanLayoutComparison = ScanLayoutComparison.Unknown,
            AlternativeFallback = alternativeFallback,
            FirstOrdinal = alternativeFallback ? null : page.FirstOrdinal,
            CurrentMatch = (MatchStatus)page.Evaluation.Decision,
            CurrentRuleResults = countEvaluation.Rules.Select((rule, index) => new RuleResult(ids[index],
                (MatchStatus)rule.Decision, rule.Count, rule.CountComplete)).ToArray()
        };
        HitNavigationContract.Validate(response, request);
        token.ThrowIfCancellationRequested();
        return response;
        }
        finally { if (!borrowed && source is not null) await source.DisposeAsync().ConfigureAwait(false); }
    }

    private async Task<HitNavigationResponse> NavigateCurrentGroupedAsync(HitNavigationRequest request, ScanRequest frozen,
        ResultItem item, byte[] original, string[] ids, int? root, CompiledRuleMatcher matcher, RuleMatchContext context,
        ContentReadSession session, (long Size, DateTimeOffset Modified) before, NavigationCursor? boundary, AnchorAttempt attempt, CancellationToken token)
    {
        var ranges = session.MatchRanges.ToArray();
        using var layout = new NavigationLayoutReader(session.Reader);
        var allowed = AllowedOccurrences(ranges) ?? throw new InvalidDataException("文档内容范围无法确认。");
        var read = await AlternativeDocumentRead.ReadAsync(session, layout, matcher, context, ids, root, boundary,
            request.Backward, request.PageSize, 32768, 16384, 250000, allowed,
            offset => HitLabel(session.DescribeOffset(offset)), token,
            anchor: attempt.Replay is null && request.Anchor is { } target ? new(target.Offset, target.Length) : null,
            replay: attempt.Replay, requireExplanation: false).ConfigureAwait(false);
        var selectedCompleteOrdinary = session.Coverage == ReadCoverage.Complete && root is { } selected &&
            selected < read.Physical.Rules.Count && read.Physical.Rules[selected].CountComplete &&
            matcher.HasOnlyIncompleteLegacyCounts(read.Physical);
        if (session.Protected || session.SourceChangedDuringRead || item.ArchiveMember is null && item.MailAttachment is null && before != Metadata(item.Path) ||
            session.Coverage is not (ReadCoverage.Complete or ReadCoverage.Partial) ||
            read.Physical.CountComplete != (session.Coverage == ReadCoverage.Complete) && !selectedCompleteOrdinary ||
            session.ContentStatusAt(0) != PreviewContentStatus.Available ||
            session.SourceHash is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
            request.ExpectedSourceHash is { } expected && (!string.Equals(expected, hash, StringComparison.OrdinalIgnoreCase) ||
                request.ExpectedProvider != session.Provider) ||
            read.Page.Locations.Any(hit => session.ContentStatusAt(hit.Offset) != PreviewContentStatus.Available ||
                hit.Alternative is { } other && session.ContentStatusAt(other.Offset) != PreviewContentStatus.Available))
            throw new IOException("文件内容已变化，请重新查找。");
        var layoutHash = layout.Finish(session, ranges, request, frozen, token);
        if (request.ExpectedLayoutHash is { } previous && !string.Equals(previous, layoutHash, StringComparison.OrdinalIgnoreCase))
            throw new IOException("读取结果已变化，请重新查找。");
        var latest = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
        if (!original.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latest, Protocol.Json)) ||
            !JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(GetJob(request.JobId, token).Request, Protocol.Json)))
            throw new ArgumentException("查找记录已变化，请重新选择。");
        var response = new HitNavigationResponse(AttachContentRanges(read.Page.Locations, session.Provider, ranges), read.Page.EligibleCount, read.Page.HasPrevious,
            read.Page.HasNext, hash, session.Provider, session.Coverage, layoutHash)
        {
            ScanLayoutComparison = ScanLayoutComparison.Unknown, AlternativeGrouping = true, FirstOrdinal = read.Page.FirstOrdinal,
            ResolvedAnchor = read.ResolvedAnchor is { } resolved ? new(resolved.Offset, resolved.Length) : null,
            CurrentMatch = (MatchStatus)read.Physical.Decision,
            CurrentRuleResults = read.Physical.Rules.Select((rule, index) => new RuleResult(ids[index],
                (MatchStatus)rule.Decision, read.Logical.Rules[index], rule.CountComplete)).ToArray()
        };
        HitNavigationContract.Validate(response, request);
        attempt.Pending = read.AnchorReplay;
        token.ThrowIfCancellationRequested(); return response;
    }

    private sealed class NavigationRead(ContentReadSession session, NavigationLayoutReader layout,
        ContentRange[] ranges, NavigationEvaluation page, ContentReadSession? ownedRetry) : IAsyncDisposable
    {
        public ContentReadSession Session { get; } = session;
        public NavigationLayoutReader Layout { get; } = layout;
        public ContentRange[] Ranges { get; } = ranges;
        public NavigationEvaluation Page { get; } = page;

        public async ValueTask DisposeAsync()
        {
            try { Layout.Dispose(); }
            finally { if (ownedRetry is not null) await ownedRetry.DisposeAsync().ConfigureAwait(false); }
        }
    }

    private static async Task<NavigationRead> ReadNavigationAsync(ContentReadSession original,
        CompiledRuleMatcher matcher, RuleMatchContext context, NavigationCursor? boundary,
        HitNavigationRequest request, int? requestedRoot, bool drainEmpty, CancellationToken token,
        bool preserveUnconfirmedLegacy = false, Action? resetEvidence = null,
        Action<long, int, ulong, string, int, ContentReadSession>? observeEvidence = null,
        Action<ReadOnlyMemory<char>>? observeSource = null, Action<IReadOnlyList<ContentRange>>? observeRanges = null,
        Action<long, int, ConfiguredMatchTerm, ulong, string, int>? observeTerms = null)
    {
        if ((resetEvidence is null) != (observeEvidence is null) || observeSource is not null && observeEvidence is null ||
            observeRanges is not null && observeSource is null || observeTerms is not null && observeEvidence is null)
            throw new ArgumentException("位置暂存信息无效。");
        var layout = new NavigationLayoutReader(original.Reader, observeSource);
        ContentReadSession? retry = null;
        try
        {
            var ranges = Ranges(original);
            var page = await ReadPassAsync(original, layout, ranges).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (original is not ITextEncodingRetry { HasUndecodableUnmarkedText: true } failed)
                return new(original, layout, ranges, page, null);

            if (!failed.SourceStayedStable || original.SourceHash is not { Length: 64 } firstHash || !firstHash.All(Uri.IsHexDigit))
                throw new IOException("当前内容暂时无法确认，请重新检查。");
            retry = await failed.OpenStrictGbRetryAsync(token).ConfigureAwait(false);
            if (retry is null) throw new IOException("当前内容暂时无法确认，请重新检查。");
            layout.Dispose();
            layout = new NavigationLayoutReader(retry.Reader, observeSource);
            ranges = Ranges(retry);
            page = await ReadPassAsync(retry, layout, ranges).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (TextRetryGuard.MayReadAsciiPrefix(original, retry))
            {
                var prefix = await failed.OpenAsciiPrefixRetryAsync(token).ConfigureAwait(false)
                    ?? throw new IOException("当前内容暂时无法确认，请重新检查。");
                try { await retry.DisposeAsync().ConfigureAwait(false); }
                catch { await prefix.DisposeAsync().ConfigureAwait(false); throw; }
                retry = prefix;
                layout.Dispose();
                layout = new NavigationLayoutReader(retry.Reader, observeSource);
                ranges = Ranges(retry);
                page = await ReadPassAsync(retry, layout, ranges).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!TextRetryGuard.ConfirmAsciiPrefix(original, retry))
                    throw new IOException("当前内容暂时无法确认，请重新检查。");
                return new(retry, layout, ranges, page, retry);
            }
            if (retry is not ITextEncodingRetry { SourceStayedStable: true } || retry.Coverage != ReadCoverage.Complete ||
                retry.SourceHash is not { Length: 64 } nextHash || !nextHash.All(Uri.IsHexDigit) ||
                !string.Equals(firstHash, nextHash, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(original.Provider, retry.Provider, StringComparison.Ordinal))
                throw new IOException("当前内容暂时无法确认，请重新检查。");
            return new(retry, layout, ranges, page, retry);
        }
        catch
        {
            try { layout.Dispose(); }
            finally { if (retry is not null) await retry.DisposeAsync().ConfigureAwait(false); }
            throw;
        }

        static ContentRange[] Ranges(ContentReadSession session)
        {
            if (session.MatchRanges.Count > 10000) throw new InvalidDataException("读取布局范围过多。");
            return session.MatchRanges.ToArray();
        }

        async Task<NavigationEvaluation> ReadPassAsync(ContentReadSession session, NavigationLayoutReader reader, ContentRange[] ranges)
        {
            NavigationEvaluation page;
            if (observeEvidence is null)
                page = await matcher.NavigateAsync(reader, context, boundary, request.Backward, request.PageSize,
                    requestedRoot, () => session.Coverage == ReadCoverage.Complete, AllowedOccurrences(ranges), token, session.LineBreaks,
                    preserveUnconfirmedLegacy).ConfigureAwait(false);
            else
            {
                if (session.AlternativeGroups.Count != 0) throw new InvalidDataException("文档需要使用合并位置读取。");
                // Encoding retries must discard every provisional position from the preceding pass.
                resetEvidence!();
                observeRanges?.Invoke(ranges);
                void ResetReplayEvidence()
                {
                    resetEvidence!();
                    observeRanges?.Invoke(ranges);
                }
                void Position(long offset, int length, ulong roots, string block, int start) =>
                    observeEvidence(offset, length, roots, block, start, session);
                var evaluation = observeTerms is null
                    ? await matcher.StreamEvidenceAsync(reader, context, Position,
                        () => session.Coverage == ReadCoverage.Complete, AllowedOccurrences(ranges), token, session.LineBreaks,
                        reset: ResetReplayEvidence, replaySource: observeSource).ConfigureAwait(false)
                    : await matcher.StreamTermEvidenceAsync(reader, context, Position, observeTerms,
                        () => session.Coverage == ReadCoverage.Complete, AllowedOccurrences(ranges), token, session.LineBreaks,
                        reset: ResetReplayEvidence, replaySource: observeSource).ConfigureAwait(false);
                page = new(evaluation, [], 0, false, false);
            }
            if (drainEmpty)
            {
                var buffer = new char[8192];
                while (await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) != 0) { }
            }
            if (session.SourceChangedDuringRead)
                throw new IOException("文件读取时发生变化，请重新查找。");
            return page;
        }
    }

    private static HitNavigationLocation[] AttachContentRanges(HitNavigationLocation[] locations, string provider, IReadOnlyList<ContentRange> ranges)
    {
        if (provider != "document:segments-v1") return locations;
        return locations.Select(hit => AttachContentRange(hit, ranges)).ToArray();
    }

    private static HitContentRange FindContentRange(IReadOnlyList<ContentRange> ranges, long offset, int length)
    {
        var low = 0; var high = ranges.Count - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var range = ranges[middle];
            if (offset < range.Offset) high = middle - 1;
            else if (offset >= range.Offset + range.Length) low = middle + 1;
            else if (offset <= range.Offset + range.Length - length) return new(range.Offset, range.Length);
            else break;
        }
        throw new InvalidDataException("匹配位置超出文档内容范围。");
    }

    private static HitNavigationLocation AttachContentRange(HitNavigationLocation hit, IReadOnlyList<ContentRange> ranges)
    {
        static (long Offset, string Text) Clip(long offset, string text, HitContentRange range)
        {
            var first = (int)Math.Max(0, range.Offset - offset);
            var end = (int)Math.Min(text.Length, range.Offset + range.Length - offset);
            if (first > end || first > text.Length || end < 0) throw new InvalidDataException("匹配内容范围无法确认。");
            var result = text[first..end];
            if (!PreviewLayoutContract.WellFormed(result)) throw new InvalidDataException("匹配内容范围无法确认。");
            return (offset + first, result);
        }
        var range = FindContentRange(ranges, hit.Offset, hit.Length);
        var context = Clip(hit.ContextOffset, hit.ContextText, range);
        HitNavigationAlternative? alternative = null;
        if (hit.Alternative is { } other)
        {
            var otherRange = FindContentRange(ranges, other.Offset, other.Length);
            var otherContext = Clip(other.ContextOffset, other.ContextText, otherRange);
            alternative = other with { ContentRange = otherRange, ContextOffset = otherContext.Offset, ContextText = otherContext.Text };
        }
        return hit with { ContentRange = range, ContextOffset = context.Offset, ContextText = context.Text, Alternative = alternative };
    }

    private static string? HitLabel(string? text)
    {
        if (text is not { Length: > 1024 }) return text;
        var end = 1023;
        if (char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end])) end--;
        return text[..end] + "…";
    }
}
