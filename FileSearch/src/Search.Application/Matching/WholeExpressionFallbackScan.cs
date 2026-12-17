using System.Text.Json;
using Search.Contracts;

namespace Search.Application;

/// <summary>Sequential converted/raw orchestration. No production option enables this yet.</summary>
internal static class WholeExpressionFallbackScan
{
    internal const string UnselectedProvider = UnselectedContentSource.Provider;
    internal sealed record Outcome(ResultItem Result, ResultItem Converted, ResultItem? Raw, MatchStatus? CombinedDecision, JointContentRejection? RejectionProof = null);

    internal static async Task<Outcome> RunAsync(ScanRequest request,
        Func<TextReadOptions, CancellationToken, Task<ResultItem>> read, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(read); token.ThrowIfCancellationRequested();
        var frozen = RequestSnapshot.Copy(request);
        if (frozen.CompressedDocumentMode is not (CompressedDocumentReadMode.ExtractedText or CompressedDocumentReadMode.Deep) ||
            frozen.ResultScope is not null || frozen.Content is null && frozen.SelectedRules.Length == 0)
            throw new ArgumentException("此双来源查找需要普通冻结正文条件，不能再次回退或扩大结果范围。");
        var ids = (frozen.Content is null ? [] : new[] { "" }).Concat(frozen.SelectedRules.Select(rule => rule.Id)).ToArray();
        if (ids.Length is < 1 or > 64 || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new ArgumentException("双来源规则身份无效。");
        var policy = new WholeExpressionFallback(ids.Length, frozen.RuleRelation, frozen.RequireContentAndAnyRule);
        var rejection = new JointContentRejectionProof(frozen);
        var options = TextReadOptions.From(frozen);
        var converted = Copy(await read(options, token).ConfigureAwait(false));
        token.ThrowIfCancellationRequested();
        if (converted.Match == MatchStatus.Matched)
            return new(converted, converted, null, MatchStatus.Matched);
        // Only the established local compressed-document route is eligible.
        // Do not reinterpret text, containers, disabled converters or name-only results.
        var failedConversion = FailedConversion(converted);
        if (!(OrdinaryDocument(converted) || failedConversion) || !SelectedContentSourceContract.SupportsRawParts(converted.Extension) ||
            DocumentReaderSelection.IsDisabled(options.DocumentReaders, converted.Extension))
            return new(converted, converted, null, null);
        var primary = Observe(converted, WholeExpressionFallback.Origin.Converted);
        if (converted.ChangedDuringRead || primary is null && !failedConversion)
            return new(Unselected(converted, null, "正文身份或完整规则观察无法确认，未进行二次读取。"), converted, null, null);

        ResultItem raw;
        try { raw = Copy(await read(options with { CompressedDocumentMode = CompressedDocumentReadMode.RawTextParts }, token).ConfigureAwait(false)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            return new(Unselected(converted, null, LegacySnapshotCleanup.AddToFailureReason("原始文字部件读取未完成，不能视为没有命中。", error)), converted, null, null);
        }
        token.ThrowIfCancellationRequested();
        if (raw.ChangedDuringRead || raw.JobId != converted.JobId || raw.Id != converted.Id || raw.Path != converted.Path ||
            raw.Size != converted.Size || raw.Modified != converted.Modified ||
            !StringComparer.OrdinalIgnoreCase.Equals(raw.SourceHash, converted.SourceHash))
            return new(Unselected(converted, raw, ResultItem.ChangedDuringReadReason), converted, raw, null);
        var secondary = Observe(raw, WholeExpressionFallback.Origin.Raw);
        if (secondary is null)
            return new(Unselected(converted, raw, "原始文字部件身份或完整规则观察无法确认。"), converted, raw, null);
        // A failed conversion has no expression rejection to combine. Its verified
        // original-byte hash may only bind a later independent raw success.
        // Raw rejection cannot turn the absent converted observation into false.
        var selected = primary is null ? null : policy.Select(primary, secondary);
        if (secondary.Decision == MatchStatus.Matched)
        {
            // Never combine counts/locations/rule vectors from the first pass.
            var result = raw with { SelectedContentSource = new(1, SelectedContentSourceContract.RawDocumentParts,
                raw.SourceHash!, raw.ScanLayoutIdentity!) };
            SelectedContentSourceContract.Validate(result);
            return new(result, converted, raw, MatchStatus.Matched);
        }
        // A joint rejection carries its own two-observation proof. Its public
        // rule vector remains unknown: no single-source counts or coordinates
        // can be invented from two independently rejected expressions.
        var decision = selected?.Decision ?? MatchStatus.Undetermined;
        var joint = decision == MatchStatus.NotMatched ? rejection.Capture(converted, raw) : null;
        var pending = Unselected(converted, raw, "两次读取未选定可确认的命中来源；不能合并为单来源计数或规则依据。")
            with { JointContentRejection = joint,
                Provider = joint is null ? UnselectedProvider : UnselectedContentSource.RejectedProvider,
                Match = joint is null ? MatchStatus.Undetermined : MatchStatus.NotMatched,
                Reason = joint is null ? "两次读取不能确认整个表达式。" : "正文及原始文字部件分别拒绝整个表达式；逐规则结果与计数不能合并。" };
        if (joint is not null) rejection.ValidateFor(joint, pending);
        return new(pending, converted, raw, decision, joint);

        WholeExpressionFallback.Observation? Observe(ResultItem item, WholeExpressionFallback.Origin origin)
        {
            if (!OrdinaryDocument(item) || item.SourceHash is not { Length: 64 } || !item.SourceHash.All(Uri.IsHexDigit) ||
                item.ScanLayoutIdentity is not { Length: 67 } ||
                !(item.ScanLayoutIdentity.StartsWith("v1:", StringComparison.Ordinal) || item.ScanLayoutIdentity.StartsWith("v2:", StringComparison.Ordinal)) ||
                !item.ScanLayoutIdentity.AsSpan(3).ToArray().All(Uri.IsHexDigit) || item.RuleResults.Length != ids.Length ||
                item.RuleResults.Select(rule => rule.RuleId).Distinct(StringComparer.Ordinal).Count() != ids.Length ||
                item.RuleResults.Any(rule => !ids.Contains(rule.RuleId, StringComparer.Ordinal))) return null;
            if (origin == WholeExpressionFallback.Origin.Raw &&
                (item.Coverage != ReadCoverage.Partial || item.CountComplete || !item.ScanLayoutIdentity.StartsWith("v1:", StringComparison.Ordinal))) return null;
            var byId = item.RuleResults.ToDictionary(rule => rule.RuleId, StringComparer.Ordinal);
            var observation = policy.Observe(origin, item.SourceHash, item.ScanLayoutIdentity, ids.Select(id => byId[id].Match).ToArray());
            return observation.Decision == item.Match ? observation : null;
        }
        ResultItem Unselected(ResultItem primaryItem, ResultItem? rawItem, string why) => primaryItem with
        {
            Match = MatchStatus.Undetermined, Coverage = ReadCoverage.Partial, FailureKind = null, MatchCount = 0, CountComplete = false,
            Provider = UnselectedProvider, SourceHash = null, ScanLayoutIdentity = null, SelectedContentSource = null,
            Locations = [], MetadataMatches = null, FileHashes = null, DeferredSearch = null, Recheck = null,
            RuleResults = ids.Select(id => new RuleResult(id, MatchStatus.Undetermined, 0, false)).ToArray(),
            Reason = why + $" 正文观察：{primaryItem.Match}/{primaryItem.Coverage}；原始部件观察：" +
                (rawItem is null ? "未确认。" : $"{rawItem.Match}/{rawItem.Coverage}。")
        };
    }

    // "document" failures with a full original-byte digest are emitted only
    // after LocalContentReader's staged source copy; no layout is invented.
    // Missing assets/hash, thrown I/O/cleanup failures and changed sources do
    // not qualify. The raw reader independently enforces its protection policy.
    private static bool FailedConversion(ResultItem item) => !item.IsDirectory && item.ArchiveMember is null &&
        item.MailAttachment is null && item.FileHashes is null && item.MetadataMatches is null &&
        item.DeferredSearch is null && item.Recheck is null && item.SelectedContentSource is null &&
        !item.ChangedDuringRead && item.Provider == "document" && item.Coverage == ReadCoverage.Unreadable &&
        item.Match == MatchStatus.Undetermined && item.SourceHash is { Length: 64 } hash && hash.All(Uri.IsHexDigit);

    private static bool OrdinaryDocument(ResultItem item) => !item.IsDirectory && item.ArchiveMember is null &&
        item.MailAttachment is null && item.FileHashes is null && item.DeferredSearch is null && item.Recheck is null &&
        item.SelectedContentSource is null && item.Provider == "document:segments-v1" &&
        item.Coverage is ReadCoverage.Complete or ReadCoverage.Partial;

    private static ResultItem Copy(ResultItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.RuleResults is null || item.Locations is null || item.RuleResults.Length > 64 || item.Locations.Length > 10000 ||
            item.RuleResults.Any(rule => rule is null || rule.RuleId is null || !Enum.IsDefined(rule.Match) || rule.MatchCount < 0) ||
            item.Locations.Any(hit => hit is null) || item.SelectedContentSource is not null || item.JointContentRejection is not null || !Enum.IsDefined(item.Match) ||
            BufferCharge.Result(item) > 4L * Protocol.MaxFrameBytes)
            throw new InvalidDataException("双来源读取观察超过容量。");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json);
        if (bytes.Length > Protocol.MaxFrameBytes) throw new InvalidDataException("双来源读取观察超过容量。");
        return JsonSerializer.Deserialize<ResultItem>(bytes, Protocol.Json) ?? throw new InvalidDataException("读取观察缺失。");
    }
}
