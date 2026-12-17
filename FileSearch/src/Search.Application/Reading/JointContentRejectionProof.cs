using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;

namespace Search.Application;

/// <summary>
/// Recomputable joint rejection, not a single-source zero-count result.
/// Request identity uses this codec version's frozen JSON; it is not a
/// cross-version semantic fingerprint and must not be silently upgraded.
/// </summary>
public sealed class JointContentRejectionProof
{
    private readonly string requestIdentity;
    private readonly string[] ruleIds;
    private readonly RuleRelation relation;
    private readonly bool requireFirst;

    public JointContentRejectionProof(ScanRequest request)
    {
        var frozen = RequestSnapshot.Copy(request);
        if (frozen.CompressedDocumentMode is not (CompressedDocumentReadMode.ExtractedText or CompressedDocumentReadMode.Deep) ||
            frozen.ResultScope is not null || frozen.Content is null && frozen.SelectedRules.Length == 0)
            throw new ArgumentException("联合拒绝要求普通冻结正文请求。");
        ruleIds = (frozen.Content is null ? Array.Empty<string>() : new[] { "" })
            .Concat(frozen.SelectedRules.Select(rule => rule.Id)).ToArray();
        if (ruleIds.Length is < 1 or > 64 || ruleIds.Distinct(StringComparer.Ordinal).Count() != ruleIds.Length)
            throw new ArgumentException("联合拒绝的规则身份无效。");
        relation = frozen.RuleRelation; requireFirst = frozen.RequireContentAndAnyRule;
        _ = new WholeExpressionFallback(ruleIds.Length, relation, requireFirst);
        // Freeze all settings, including name gates/case/reader selection. A
        // hash of only the words would let unrelated requests reuse a proof.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json);
        if (bytes.Length > Protocol.MaxFrameBytes) throw new ArgumentException("联合拒绝请求超过容量。");
        requestIdentity = "deep-request-v1:" + Convert.ToHexString(SHA256.HashData(bytes));
    }

    internal JointContentRejection Capture(ResultItem converted, ResultItem raw)
    {
        if (!Eligible(converted) || !Eligible(raw) ||
            converted.Match != MatchStatus.NotMatched || raw.Match != MatchStatus.NotMatched ||
            converted.JobId != raw.JobId || converted.Id != raw.Id || converted.Path != raw.Path ||
            converted.Size != raw.Size || converted.Modified != raw.Modified ||
            !StringComparer.OrdinalIgnoreCase.Equals(converted.SourceHash, raw.SourceHash))
            throw new ArgumentException("联合拒绝的两份观察不是同一任务及源文件。");
        var proof = new JointContentRejection(1, requestIdentity, converted.JobId, converted.Id, converted.Path,
            converted.Size, converted.Modified, converted.SourceHash!,
            Observe(converted), Observe(raw));
        Validate(proof);
        return proof;
    }

    internal void Validate(JointContentRejection proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        _ = JointContentRejectionCodec.Write(proof);
        if (proof.Format != 1 || proof.RequestIdentity != requestIdentity ||
            string.IsNullOrWhiteSpace(proof.JobId) || string.IsNullOrWhiteSpace(proof.ItemId) ||
            string.IsNullOrWhiteSpace(proof.Path) || proof.Size < 0 || !Hash(proof.SourceHash))
            throw new ArgumentException("联合拒绝版本、请求或源身份无效。");
        ValidateObservation(proof.Converted, raw: false);
        ValidateObservation(proof.Raw, raw: true);
    }

    public void ValidateFor(JointContentRejection proof, ResultItem result)
    {
        Validate(proof);
        ArgumentNullException.ThrowIfNull(result);
        UnselectedContentSource.Validate(result);
        if (!UnselectedContentSource.IsJoint(result.Provider)) throw new ArgumentException("联合拒绝必须使用独立双来源记录。");
        if (result.RuleResults.Length != ruleIds.Length ||
            !result.RuleResults.Select(rule => rule.RuleId).OrderBy(id => id, StringComparer.Ordinal)
                .SequenceEqual(ruleIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal))
            throw new ArgumentException("联合拒绝结果缺少固定规则清单。");
        if (proof.JobId != result.JobId || proof.ItemId != result.Id || proof.Path != result.Path ||
            proof.Size != result.Size || proof.Modified != result.Modified ||
            result.IsDirectory || result.ArchiveMember is not null || result.MailAttachment is not null ||
            !SelectedContentSourceContract.SupportsRawParts(result.Extension))
            throw new ArgumentException("联合拒绝不能移植到其他结果身份。");
    }

    private void ValidateObservation(ContentRejectionObservation observation, bool raw)
    {
        if (observation is null || observation.LayoutIdentity is not { Length: 67 } layout ||
            !(layout.StartsWith("v1:", StringComparison.Ordinal) || !raw && layout.StartsWith("v2:", StringComparison.Ordinal)) ||
            !Hash(layout[3..]) || observation.Coverage is not (ReadCoverage.Complete or ReadCoverage.Partial) ||
            raw && observation.Coverage != ReadCoverage.Partial ||
            observation.Rules is null || observation.Rules.Length != ruleIds.Length)
            throw new ArgumentException("联合拒绝来源布局、覆盖或规则清单无效。");
        var decisions = new MatchStatus[ruleIds.Length];
        for (var index = 0; index < ruleIds.Length; index++)
        {
            var rule = observation.Rules[index];
            if (rule is null || rule.RuleId != ruleIds[index] || !Enum.IsDefined(rule.Match))
                throw new ArgumentException("联合拒绝不能遗漏、重复、换序或替换规则。");
            decisions[index] = rule.Match;
        }
        if (RuleResultLogic.Combine(decisions, relation, requireFirst) != MatchStatus.NotMatched)
            throw new ArgumentException("联合拒绝必须由每份来源独立否定整个表达式。");
    }

    private ContentRejectionObservation Observe(ResultItem item)
    {
        if (item.RuleResults is null || item.RuleResults.Length != ruleIds.Length ||
            item.RuleResults.Any(rule => rule is null) ||
            item.RuleResults.Select(rule => rule.RuleId).Distinct(StringComparer.Ordinal).Count() != ruleIds.Length)
            throw new ArgumentException("联合拒绝规则清单无效。");
        var byId = item.RuleResults.ToDictionary(rule => rule.RuleId, StringComparer.Ordinal);
        if (ruleIds.Any(id => !byId.ContainsKey(id))) throw new ArgumentException("联合拒绝缺少冻结规则。");
        return new(item.ScanLayoutIdentity!, item.Coverage,
            ruleIds.Select(id => new ContentRejectionRule(id, byId[id].Match)).ToArray());
    }

    private static bool Eligible(ResultItem item) => item is not null && !item.IsDirectory &&
        item.ArchiveMember is null && item.MailAttachment is null && item.DeferredSearch is null && item.Recheck is null &&
        item.SelectedContentSource is null && item.FileHashes is null && item.Provider == "document:segments-v1" &&
        SelectedContentSourceContract.SupportsRawParts(item.Extension) && Hash(item.SourceHash);
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
