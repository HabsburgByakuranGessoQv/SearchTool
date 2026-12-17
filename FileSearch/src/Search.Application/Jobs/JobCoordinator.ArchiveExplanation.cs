using Search.Contracts;
using Search.Engine;
using System.Text.Json;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private async Task<ExplainResponse> ExplainArchiveMemberAsync(ScanRequest frozen, ResultItem item,
        CompiledRuleMatcher matcher, string hash, string retry, CancellationToken token)
    {
        var member = item.ArchiveMember is null ? null : ArchiveMemberContract.Copy(item.ArchiveMember);
        var mail = item.MailAttachment is null ? null : MailAttachmentContract.CopyResult(item);
        if (member is null && mail is null || member is not null && (mail is not null || item.Path != member.ContainerPath ||
            item.Id != ArchiveMemberContract.ResultId(member) || item.Size != member.UncompressedSize))
            throw new ArgumentException("内部文件信息不一致，请重新选择。");
        var label = mail is null ? "压缩包内文件" : "邮件附件";
        try
        {
            var context = member is not null ? matcher.PrepareArchiveMember(member, token) : matcher.PrepareMailAttachment(mail!, token);
            var ids = RuleIds(frozen);
            var preserveLegacy = (item.Provider == "text" || item.Provider == "document:segments-v1" &&
                item.ScanLayoutIdentity?.StartsWith("v1:", StringComparison.Ordinal) == true) && item.Coverage == ReadCoverage.Complete &&
                !item.CountComplete && HasUnconfirmedLegacyRule(item, frozen);
            var original = JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json);
            var originalRequest = JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json);
            const long archiveLimit = 4L * 1024 * 1024 * 1024;
            const long memberLimit = 1024L * 1024 * 1024;
            async Task<ExplainResponse> ReadAsync(ContentReadSession session, CancellationToken cancellation)
            {
                    if (session.Protected || session.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned or ReadCoverage.Excluded)
                        return new ExplainResponse(false, session.Reason ?? $"这个文件暂时无法核对，请{retry}。", []);
                    MatchEvaluation evaluation;
                    string? groupingLayout = null;
                    if (item.ScanLayoutIdentity?.StartsWith("v2:", StringComparison.Ordinal) == true)
                    {
                        if (session.Provider != "document:segments-v1" || session.AlternativeGroups.Count == 0 && !session.AlternativeGroupsConfirmed || !matcher.NeedsBody(context))
                            return new(false, $"读取结果与记录不一致，请{retry}后查看说明。", []);
                        try
                        {
                            using var layout = new NavigationLayoutReader(session.Reader);
                            var grouped = await AlternativeDocumentRead.ReadAsync(session, layout, matcher, context, ids, null,
                                null, false, 1, 32768, 16384, 250000,
                                AllowedOccurrences(session.MatchRanges) ?? throw new InvalidDataException("文档内容范围无法确认。"),
                                offset => HitLabel(session.DescribeOffset(offset)), cancellation,
                                preserveUnconfirmedLegacy: !item.CountComplete && HasUnconfirmedLegacyRule(item, frozen),
                                allowUnconfirmedExplanation: !item.CountComplete && HasUnconfirmedLegacyRule(item, frozen)).ConfigureAwait(false);
                            cancellation.ThrowIfCancellationRequested();
                            if (session.SourceChangedDuringRead)
                                return new(false, $"未能完整核对这个文件，请{retry}。", []);
                            groupingLayout = layout.FinishIntrinsic(session, session.MatchRanges.ToArray(), cancellation);
                            evaluation = grouped.Physical with { Count = grouped.Logical.Total,
                                Rules = grouped.Physical.Rules.Select((rule, index) => rule with { Count = grouped.Logical.Rules[index] }).ToArray() };
                        }
                        catch (AlternativeCapacityException)
                        { return new(false, "匹配位置过多或较复杂，暂时无法核对说明。可打开文件查看原文，或减少查找词后重新查找。", []); }
                    }
                    else if (preserveLegacy && item.Provider == "document:segments-v1")
                        (evaluation, groupingLayout) = await ExplainUnconfirmedDocumentAsync(matcher, session, context, cancellation).ConfigureAwait(false);
                    else evaluation = await EvaluateContentAsync(matcher, session, context, cancellation, explain: true, preserveUnconfirmedLegacy: preserveLegacy).ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();
                    var failed = session as ITextEncodingRetry;
                    var needsRetry = failed?.HasUndecodableUnmarkedText == true;
                    if (needsRetry && (!failed!.SourceStayedStable || session.SourceHash is not { Length: 64 } first || !first.All(Uri.IsHexDigit)))
                        return new(false, $"未能完整核对这个文件，请{retry}。", []);
                    await using var gb = needsRetry ? await failed!.OpenStrictGbRetryAsync(cancellation).ConfigureAwait(false) : null;
                    if (needsRetry && gb is null) return new(false, $"未能确认这个文件的文字编码，请{retry}。", []);
                    if (gb is not null)
                    {
                        if (gb.Protected || gb.Coverage is ReadCoverage.Unreadable or ReadCoverage.NotScanned or ReadCoverage.Excluded)
                            return new(false, $"未能完整核对这个文件，请{retry}。", []);
                        evaluation = await EvaluateContentAsync(matcher, gb, context, cancellation, explain: true, preserveUnconfirmedLegacy: preserveLegacy).ConfigureAwait(false);
                        cancellation.ThrowIfCancellationRequested();
                        if (gb.SourceChangedDuringRead)
                            return new(false, $"未能完整核对这个文件，请{retry}。", []);
                        if (gb.SourceHash is { Length: 64 } gbHash && gbHash.All(Uri.IsHexDigit) &&
                            !StringComparer.OrdinalIgnoreCase.Equals(session.SourceHash, gbHash))
                            return new(true, $"{label}已变化，请{retry}后查看说明。", []);
                        if (!TextRetryGuard.MayReadAsciiPrefix(session, gb) && (gb is not ITextEncodingRetry { SourceStayedStable: true } ||
                            gb.Coverage != ReadCoverage.Complete || gb.SourceHash is not { Length: 64 } checkedHash ||
                            !checkedHash.All(Uri.IsHexDigit) || session.Provider != gb.Provider))
                            return new(false, $"未能完整核对这个文件，请{retry}。", []);
                    }
                    var needsPrefix = gb is not null && TextRetryGuard.MayReadAsciiPrefix(session, gb);
                    await using var prefix = needsPrefix ? await failed!.OpenAsciiPrefixRetryAsync(cancellation).ConfigureAwait(false) : null;
                    if (needsPrefix && prefix is null) return new(false, $"未能核对已读取的内容，请{retry}。", []);
                    if (prefix is not null)
                    {
                        evaluation = await EvaluateContentAsync(matcher, prefix, context, cancellation, explain: true, preserveUnconfirmedLegacy: preserveLegacy).ConfigureAwait(false);
                        if (!TextRetryGuard.ConfirmAsciiPrefix(session, prefix))
                            return new(false, $"未能核对已读取的内容，请{retry}。", []);
                    }
                    var selected = prefix ?? gb ?? session;
                    if (session.SourceChangedDuringRead || selected.SourceChangedDuringRead || selected.SourceHash is not { Length: 64 } current || !current.All(Uri.IsHexDigit))
                        return new(false, $"未能完整核对这个文件，请{retry}。", []);
                    if (!StringComparer.OrdinalIgnoreCase.Equals(hash, current))
                        return new(true, $"{label}已变化，请{retry}后查看说明。", []);
                    if (groupingLayout is not null && !string.Equals(item.ScanLayoutIdentity![3..], groupingLayout, StringComparison.OrdinalIgnoreCase))
                        return new(false, $"读取结果与记录不一致，请{retry}后查看说明。", []);
                    if (item.Provider != selected.Provider || item.Coverage != selected.Coverage ||
                        !MatchesStoredRules(item, evaluation, ids) ||
                        (item.MetadataMatches?.Sources ?? Search.Contracts.MatchSource.None) != (Search.Contracts.MatchSource)(int)evaluation.MetadataSources)
                        return new(false, $"读取结果与记录不一致，请{retry}后查看说明。", []);
                    return new(false, selected.Coverage == ReadCoverage.Partial ? "已核对可读取的部分，其余内容尚未确认。" :
                        $"按本次条件重新核对，{label}内容与记录一致。",
                        ExplainRules(ids, evaluation, matcher.Names, context.NameRoots));
            }
            ExplainResponse response;
            if (member is not null)
            {
                if (reader is not IArchiveContentReader archives) return new(false, "当前读取组件暂不支持核对压缩包内文件。", []);
                var results = await archives.ReadArchiveMemberContentAsync<ExplainResponse>([member], archiveLimit, memberLimit, memberLimit,
                    ResultContentReadOptions.From(frozen, item), (actual, session, cancellation) =>
                    {
                        RequireArchiveMember(member, actual);
                        return ReadAsync(session, cancellation);
                    }, token).ConfigureAwait(false);
                if (results is not [{ } result] || result.Member != member || result.Failure is not null || result.Value is null)
                    return new(false, $"{label}暂时无法核对，请{retry}。", []);
                response = result.Value;
            }
            else
            {
                if (reader is not IMailAttachmentContentReader attachments) return new(false, "当前读取组件暂不支持核对邮件附件。", []);
                const long limit = 128L * 1024 * 1024;
                response = await attachments.ReadMailAttachmentContentAsync(mail!, limit, limit, ResultContentReadOptions.From(frozen, item), ReadAsync, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            var latest = store.GetItem(item.JobId, item.Id, item.Sequence, token)
                ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
            if (!original.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latest, Protocol.Json)) ||
                !originalRequest.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(GetJob(item.JobId, token).Request, Protocol.Json)))
                throw new ArgumentException("查找记录已变化，请重新选择。");
            token.ThrowIfCancellationRequested();
            return response;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is InvalidDataException || IsFileFailure(error))
        {
            token.ThrowIfCancellationRequested();
            return new(false, LegacySnapshotCleanup.AddToFailureReason(
                error is InvalidDataException ? "内部文件信息无法确认，请重新检查。" : FailureMessage(error), error), []);
        }
    }
}
