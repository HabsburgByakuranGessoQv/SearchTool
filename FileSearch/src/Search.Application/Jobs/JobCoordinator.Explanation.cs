using Search.Contracts;
using Search.Engine;
using System.Text.Json;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    public async Task<ExplainResponse> ExplainAsync(ExplainRequest request, CancellationToken token = default)
    {
        using var cleanup = LegacySnapshotCleanup.Observe();
        try
        {
            var response = await ExplainCoreAsync(request, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return response with { Reason = cleanup.AddToReason(response.Reason) };
        }
        catch (Exception error) { cleanup.AttachTo(error); throw; }
    }

    private async Task<ExplainResponse> ExplainCoreAsync(ExplainRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Sequence <= 0) throw new ArgumentException("请选择有效的检查记录。");
        token.ThrowIfCancellationRequested();
        var frozen = RequestSnapshot.Copy(GetJob(request.JobId, token).Request);
        var item = store.GetItem(request.JobId, request.ItemId, request.Sequence, token) ?? throw new ArgumentException(
            frozen.IsRuleTrial ? "试用记录不存在。" : "检查记录不存在。");
        if (item.JointContentRejection is { } joint)
        {
            new JointContentRejectionProof(frozen).ValidateFor(joint, item);
            token.ThrowIfCancellationRequested();
            return new(false, "这是扫描时保存的双来源说明，未重新读取当前文件，不能据此确认文件至今未变化。正文及原始文字部件各自拒绝整个表达式，不能拼接逐规则结果、位置或计数。", [])
                { StoredJointRejection = JointContentRejectionCodec.Copy(joint) };
        }
        if (item.ArchiveMember is { } reference)
        {
            var member = ArchiveMemberContract.Copy(reference);
            if (item.Path != member.ContainerPath || item.Id != ArchiveMemberContract.ResultId(member) ||
                item.Size != member.UncompressedSize || item.DeferredSearch is not null)
                throw new ArgumentException("压缩包成员信息不一致，请重新选择。");
        }
        else if (item.MailAttachment is not null) _ = MailAttachmentContract.CopyResult(item);
        else RequireCompleteObservation(item);
        if (item.IsDirectory && item.Provider != RuleSet.NameOnlyProvider) return new(false, item.Reason ?? "文件夹没有正文条件需要核对。", []);
        var retry = frozen.IsRuleTrial ? "重新试用" : "重新扫描";
        if (item.Provider == RuleSet.NameOnlyProvider) return ExplainNameRules(frozen, item, RequestSnapshot.Create(frozen, token).Matcher, token);
        if (item.Provider == FileHashContract.Provider)
            return new(false, item.Reason ?? "请查看扫描时的文件校验结果。", []);
        if (item.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned or ReadCoverage.Excluded)
            return new(false, item.Reason ?? "这个文件尚未读取，无法核对词语。", []);
        if (item.SourceHash is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) || string.IsNullOrEmpty(item.Provider))
            return new(false, $"这条记录没有可核对的文件信息，请{retry}。", []);
        var matcher = RequestSnapshot.Create(frozen, token).Matcher;
        if (matcher is null) return new(false, "这次没有使用正文条件。", []);
        if (item.ArchiveMember is not null || item.MailAttachment is not null)
            return await ExplainArchiveMemberAsync(frozen, item, matcher, hash, retry, token).ConfigureAwait(false);
        var context = matcher.Prepare(item.Path, token);
        var preserveLegacy = (item.Provider == "text" || item.Provider == "document:segments-v1" &&
            item.ScanLayoutIdentity?.StartsWith("v1:", StringComparison.Ordinal) == true) && item.Coverage == ReadCoverage.Complete &&
            !item.CountComplete && HasUnconfirmedLegacyRule(item, frozen);
        var originalRecord = JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json);
        var originalRequest = JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json);
        try
        {
            // Open through the reader's source policy before performing metadata I/O here.
            await using var session = await reader.OpenAsync(item.Path, ResultContentReadOptions.From(frozen, item), token).ConfigureAwait(false);
            if (session.Protected || session.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned or ReadCoverage.Excluded)
                return new(false, session.Reason ?? $"这个文件暂时无法核对，请{retry}。", []);
            var before = Metadata(item.Path);
            if (before.Size != item.Size || before.Modified != item.Modified)
                return new(true, $"文件已变化，请{retry}后查看说明。", []);
            var ids = RuleIds(frozen);
            MatchEvaluation? evaluation = null;
            string? groupingFailure = null;
            string? groupingLayout = null;
            if (item.ScanLayoutIdentity?.StartsWith("v2:", StringComparison.Ordinal) == true)
            {
                if (session.Provider != "document:segments-v1" || session.AlternativeGroups.Count == 0 && !session.AlternativeGroupsConfirmed || !matcher.NeedsBody(context))
                    groupingFailure = $"读取结果与记录不一致，请{retry}后查看说明。";
                else try
                {
                    using var layout = new NavigationLayoutReader(session.Reader);
                    var grouped = await AlternativeDocumentRead.ReadAsync(session, layout, matcher, context, ids, null,
                        null, false, 1, 32768, 16384, 250000,
                        AllowedOccurrences(session.MatchRanges) ?? throw new InvalidDataException("文档内容范围无法确认。"),
                        offset => HitLabel(session.DescribeOffset(offset)), token,
                        preserveUnconfirmedLegacy: item.Coverage == ReadCoverage.Complete && !item.CountComplete && HasUnconfirmedLegacyRule(item, frozen),
                        allowUnconfirmedExplanation: item.Coverage == ReadCoverage.Complete && !item.CountComplete && HasUnconfirmedLegacyRule(item, frozen)).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (session.SourceChangedDuringRead)
                        return new(true, $"文件已变化，请{retry}后查看说明。", []);
                    groupingLayout = layout.FinishIntrinsic(session, session.MatchRanges.ToArray(), token);
                    evaluation = grouped.Physical with
                    {
                        Count = grouped.Logical.Total,
                        Rules = grouped.Physical.Rules.Select((rule, index) => rule with { Count = grouped.Logical.Rules[index] }).ToArray()
                    };
                }
                catch (AlternativeCapacityException)
                {
                    groupingFailure = "匹配位置过多或较复杂，暂时无法核对说明。可打开文件查看原文，或减少查找词后重新查找。";
                }
            }
            else if (preserveLegacy && item.Provider == "document:segments-v1")
                (evaluation, groupingLayout) = await ExplainUnconfirmedDocumentAsync(matcher, session, context, token).ConfigureAwait(false);
            else evaluation = await EvaluateContentAsync(matcher, session, context, token, explain: true, preserveUnconfirmedLegacy: preserveLegacy).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var failed = session as ITextEncodingRetry;
            var needsEncodingRetry = failed?.HasUndecodableUnmarkedText == true;
            if (needsEncodingRetry && (!failed!.SourceStayedStable ||
                session.SourceHash is not { Length: 64 } firstHash || !firstHash.All(Uri.IsHexDigit)))
                return new(false, $"未能完整核对这个文件，请{retry}。", []);
            await using var encodingRetry = needsEncodingRetry
                ? await failed!.OpenStrictGbRetryAsync(token).ConfigureAwait(false) : null;
            if (needsEncodingRetry && encodingRetry is null)
            {
                if (before != Metadata(item.Path)) return new(true, $"文件已变化，请{retry}后查看说明。", []);
                return new(false, $"未能完整核对这个文件，请{retry}。", []);
            }
            if (encodingRetry is not null)
            {
                if (encodingRetry.Protected || encodingRetry.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned or ReadCoverage.Excluded)
                    return new(false, $"未能完整核对这个文件，请{retry}。", []);
                evaluation = await EvaluateContentAsync(matcher, encodingRetry, context, token, explain: true, preserveUnconfirmedLegacy: preserveLegacy).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (encodingRetry.SourceChangedDuringRead)
                    return new(true, $"文件已变化，请{retry}后查看说明。", []);
                if (encodingRetry.SourceHash is { Length: 64 } retryHash && retryHash.All(Uri.IsHexDigit) &&
                    !StringComparer.OrdinalIgnoreCase.Equals(session.SourceHash, retryHash))
                    return new(true, $"文件已变化，请{retry}后查看说明。", []);
                if (!TextRetryGuard.MayReadAsciiPrefix(session, encodingRetry) && (encodingRetry is not ITextEncodingRetry { SourceStayedStable: true } ||
                    encodingRetry.Coverage != ReadCoverage.Complete || encodingRetry.SourceHash is not { Length: 64 } checkedHash ||
                    !checkedHash.All(Uri.IsHexDigit) || !string.Equals(session.Provider, encodingRetry.Provider, StringComparison.Ordinal)))
                    return new(false, $"未能完整核对这个文件，请{retry}。", []);
            }
            var needsPrefix = encodingRetry is not null && TextRetryGuard.MayReadAsciiPrefix(session, encodingRetry);
            await using var asciiRetry = needsPrefix ? await failed!.OpenAsciiPrefixRetryAsync(token).ConfigureAwait(false) : null;
            if (needsPrefix && asciiRetry is null) return new(false, $"未能核对已读取的内容，请{retry}。", []);
            if (asciiRetry is not null)
            {
                evaluation = await EvaluateContentAsync(matcher, asciiRetry, context, token, explain: true, preserveUnconfirmedLegacy: preserveLegacy).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (asciiRetry.SourceHash is { Length: 64 } prefixHash && !StringComparer.OrdinalIgnoreCase.Equals(session.SourceHash, prefixHash))
                    return new(true, $"文件已变化，请{retry}后查看说明。", []);
                if (!TextRetryGuard.ConfirmAsciiPrefix(session, asciiRetry)) return new(false, $"未能核对已读取的内容，请{retry}。", []);
            }
            var selectedSession = asciiRetry ?? encodingRetry ?? session;
            var after = Metadata(item.Path);
            if (selectedSession.Protected) return new(false, frozen.IsRuleTrial
                ? "受保护文件暂不提供试用说明，请重新试用。" : "受保护文件暂不提供说明，请重新扫描。", []);
            if (before != after || session.SourceChangedDuringRead || selectedSession.SourceChangedDuringRead)
                return new(true, $"文件已变化，请{retry}后查看说明。", []);
            if (selectedSession.SourceHash is not { Length: 64 } currentHash || !currentHash.All(Uri.IsHexDigit))
                return new(false, $"未能完整核对这个文件，请{retry}。", []);
            if (!StringComparer.OrdinalIgnoreCase.Equals(hash, currentHash))
                return new(true, $"文件已变化，请{retry}后查看说明。", []);
            if (groupingFailure is not null) return new(false, groupingFailure, []);
            if (groupingLayout is not null && !string.Equals(item.ScanLayoutIdentity![3..], groupingLayout, StringComparison.OrdinalIgnoreCase))
                return new(false, $"读取结果与记录不一致，请{retry}后查看说明。", []);
            if (evaluation is null) throw new InvalidDataException("匹配说明无法确认。");
            if (item.Provider != selectedSession.Provider || item.Coverage != selectedSession.Coverage ||
                !MatchesStoredRules(item, evaluation, ids) ||
                (item.MetadataMatches?.Sources ?? Search.Contracts.MatchSource.None) != (Search.Contracts.MatchSource)(int)evaluation.MetadataSources)
                return new(false, $"读取结果与记录不一致，请{retry}后查看说明。", []);
            token.ThrowIfCancellationRequested();
            var latest = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
                ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
            if (!originalRecord.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latest, Protocol.Json)) ||
                !originalRequest.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(GetJob(request.JobId, token).Request, Protocol.Json)))
                throw new ArgumentException("查找记录已变化，请重新选择。");
            token.ThrowIfCancellationRequested();
            if (item.Provider == "document:segments-v1")
                return new(false, selectedSession.Coverage == ReadCoverage.Partial
                        ? "已核对可读取的部分，条件结果与扫描记录相同；其余内容尚未确认，文档位置仍需单独确认。"
                        : "按当前文件重新核对，条件结果与扫描记录相同；文档位置仍需单独确认。",
                    ExplainRules(ids, evaluation, matcher.Names, context.NameRoots));
            if (selectedSession.Coverage == ReadCoverage.Partial)
                return new(false, "已核对可读取的部分，其余内容尚未确认。",
                    ExplainRules(ids, evaluation, matcher.Names, context.NameRoots));
            return new(false, matcher.UsesMetadata || matcher.UsesNames
                ? "按本次条件重新核对，文件内容与记录一致；文件名和位置使用本次记录的路径。"
                : "按本次条件重新核对，文件内容与记录一致。",
                ExplainRules(ids, evaluation, matcher.Names, context.NameRoots));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (IsFileFailure(error))
        {
            token.ThrowIfCancellationRequested();
            var missing = error is (FileNotFoundException or DirectoryNotFoundException);
            return new(missing && error.InnerException is null,
                LegacySnapshotCleanup.AddToFailureReason(missing && error.InnerException is not null
                    ? "暂时无法读取这个文件，请稍后重试。" : FailureMessage(error), error), []);
        }
    }

    private static ConditionExplanation Map(ConditionEvaluation value) => new((MatchStatus)value.Decision,
        value.Words.Select(word => (MatchStatus)word).ToArray(), value.Children.Select(Map).ToArray())
    { WordSources = value.WordSources?.Select(source => (Search.Contracts.MatchSource)(int)source).ToArray() };

    private static async Task<(MatchEvaluation Evaluation, string Layout)> ExplainUnconfirmedDocumentAsync(
        CompiledRuleMatcher matcher, ContentReadSession session, RuleMatchContext context, CancellationToken token)
    {
        if (session.Provider != "document:segments-v1" || session.AlternativeGroups.Count != 0)
            throw new IOException("文档的原读取布局无法确认，请重新检查。");
        var ranges = session.MatchRanges.ToArray();
        using var layout = new NavigationLayoutReader(session.Reader);
        var evaluation = await EvaluateContentAsync(matcher, session, context, token, explain: true, content: layout,
            preserveUnconfirmedLegacy: true).ConfigureAwait(false);
        return (evaluation, layout.FinishIntrinsic(session, ranges, token));
    }

    private static Task<MatchEvaluation> EvaluateContentAsync(CompiledRuleMatcher matcher, ContentReadSession session,
        RuleMatchContext context, CancellationToken token, bool explain = false, TextReader? content = null,
        bool preserveUnconfirmedLegacy = false)
    {
        return matcher.EvaluateAsync(content ?? session.Reader, context, complete: session.Coverage == ReadCoverage.Complete,
            maxEvidence: explain ? 0 : 200, cancellationToken: token,
            completionProvider: () => session.Coverage == ReadCoverage.Complete,
            occurrenceAllowed: AllowedOccurrences(session.MatchRanges), explain: explain, lineBreaks: session.LineBreaks,
            preserveUnconfirmedLegacy: preserveUnconfirmedLegacy);
    }

    private static Task<TextScanResult> EvaluateDeferredContentAsync(CompiledRuleMatcher matcher, ContentReadSession session,
        RuleMatchContext context, CancellationToken token, TextReader? content = null) =>
        matcher.EvaluateUntilAsync(content ?? session.Reader, context, complete: session.Coverage == ReadCoverage.Complete,
            cancellationToken: token, completionProvider: () => session.Coverage == ReadCoverage.Complete,
            occurrenceAllowed: AllowedOccurrences(session.MatchRanges), lineBreaks: session.LineBreaks);

    private static Func<long, int, bool>? AllowedOccurrences(IReadOnlyList<ContentRange> ranges)
    {
        if (ranges.Count == 0) return null;
        return WithinSourceRange;

        bool WithinSourceRange(long offset, int length)
        {
            // Display separators and neighboring source ranges must never form one literal.
            var low = 0; var high = ranges.Count - 1;
            while (low <= high)
            {
                var middle = low + (high - low) / 2;
                if (ranges[middle].Offset <= offset) low = middle + 1; else high = middle - 1;
            }
            return high >= 0 && offset - ranges[high].Offset <= ranges[high].Length - length;
        }
    }
}
