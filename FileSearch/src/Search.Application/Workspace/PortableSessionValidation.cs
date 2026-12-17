using System.Text.Json;
using Search.Contracts;

namespace Search.Application;

// Import validation is deliberately separate from scan execution: it does not
// open roots, resolve external word lists, run a scan, or change saved rules.
public sealed class PortableSessionValidation
{
    private readonly PortableWorkspaceSession session;
    private readonly HashSet<string> rules;
    private readonly HashSet<string> nameRules;
    private readonly int format;

    public PortableSessionValidation(PortableWorkspaceSession value, int format = 3)
    {
        if (format is < 1 or > PortableWorkspaceContract.Format) throw Invalid("载荷版本不受支持。");
        this.format = format;
        PortableWorkspaceContract.ValidateSession(value, format);
        var request = RequestSnapshot.Copy(value.Job.Request);
        _ = RequestSnapshot.PrepareTemplate(request);
        if (JsonSerializer.SerializeToUtf8Bytes(request, Protocol.Json).Length > Protocol.MaxFrameBytes)
            throw Invalid("任务条件超过容量。");
        ValidateQuery(value.Query, request);
        session = value with { Job = value.Job with { Request = request } };
        rules = request.SelectedRules.Select(rule => rule.Id).ToHashSet(StringComparer.Ordinal);
        if (request.Content is not null) rules.Add("");
        nameRules = request.SelectedRules.Where(rule => rule.NameOnly).Select(rule => rule.Id).ToHashSet(StringComparer.Ordinal);
    }

    public void Validate(PortableWorkspaceResult value)
    {
        PortableWorkspaceContract.ValidateResult(value, session, format);
        var item = value.Item;
        var request = session.Job.Request;
        DeferredTextContract.ValidateResult(item);
        if (item.SelectedContentSource is not null) ResultContentReadOptions.ValidateSelection(request, item);
        if (item.JointContentRejection is { } proof)
        {
            try { new JointContentRejectionProof(request).ValidateFor(proof, item); }
            catch (ArgumentException error) { throw Invalid("联合拒绝证明与会话条件或结果不一致：" + error.Message); }
        }
        if ((item.DeferredSearch is not null || item.Recheck is not null) && !request.DeferMatchCounts)
            throw Invalid("按需检查记录与任务条件不一致。");
        if (item.Provider is { Length: > 128 } || item.SourceHash is { } hash && !Hash(hash) ||
            item.RuleResults.Length > 64 || item.Locations.Length > 10000 ||
            item.RuleResults.Any(rule => rule is null || rule.RuleId is null || !rules.Contains(rule.RuleId) ||
                !Enum.IsDefined(rule.Match) || rule.MatchCount < 0) ||
            item.RuleResults.Select(rule => rule.RuleId).Distinct(StringComparer.Ordinal).Count() != item.RuleResults.Length ||
            item.Locations.Any(hit => hit is null || hit.Offset < 0 || hit.Length < 0 ||
                hit.Offset > long.MaxValue - hit.Length || hit.Word is null || hit.RuleIds is null ||
                hit.RuleIds.Length > 64 || hit.RuleIds.Any(id => id is null || !rules.Contains(id))) ||
            item.Coverage == ReadCoverage.Excluded && item.Match != MatchStatus.NotMatched)
            throw Invalid("结果状态或规则依据无效。");
        // Preserve historical count contradictions as recorded. Existing count
        // presentation decides what is confirmed; import must not invent facts.
        ValidateDirectory(item, request);
        if (item.ScanLayoutIdentity is { } layout &&
            (layout.Length != 67 || !(layout.StartsWith("v1:", StringComparison.Ordinal) ||
                layout.StartsWith("v2:", StringComparison.Ordinal) && item.Provider == "document:segments-v1") ||
             !layout.Skip(3).All(Uri.IsHexDigit) || !Hash(item.SourceHash) || item.IsDirectory ||
             item.Provider is not ("text" or "document:segments-v1") ||
             item.Coverage is not (ReadCoverage.Complete or ReadCoverage.Partial)))
            throw Invalid("扫描布局身份无效。");
        if (item.ArchiveMember is { } member)
        {
            _ = ArchiveMemberContract.Copy(member);
            if (item.MailAttachment is not null || item.IsDirectory || item.DeferredSearch is not null || item.Recheck is not null ||
                ArchiveMemberContract.Describe(member).Name.Length == 0 || item.Path != member.ContainerPath ||
                item.Size != member.UncompressedSize || item.Id != ArchiveMemberContract.ResultId(member))
                throw Invalid("压缩包成员与原来源不一致。");
        }
        if (item.MailAttachment is not null) _ = MailAttachmentContract.CopyResult(item);
        ValidateHashes(item);
        if (item.MetadataMatches is { } metadata)
        {
            var copied = MetadataMatchContract.Copy(metadata, item, request);
            long characters = 0;
            foreach (var hit in item.Locations) characters += hit.Word.Length + hit.RuleIds.Sum(id => (long)id.Length);
            foreach (var hit in copied.Locations) characters += hit.Word.Length + hit.RuleIds.Sum(id => (long)id.Length);
            if (characters > 32768) throw Invalid("匹配依据超过容量。");
        }
        if (JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json).Length > Protocol.MaxFrameBytes)
            throw Invalid("单项结果超过容量。");
    }

    private static void ValidateQuery(PageRequest value, ScanRequest request)
    {
        if (value.PageSize is < 1 or > 100 || !Enum.IsDefined(value.View) ||
            value.View == ResultView.All && !request.IsRuleTrial ||
            value.Sort is not ("path" or "name" or "type" or "count" or "size" or "modified" or "created" or "accessed" or "sequence") ||
            value.Filter?.Length > 1024 || value.Cursor?.Length > 384 * 1024 ||
            value.Extension?.Length > 64 || value.Extensions is { Length: > 256 } ||
            value.Folders is { Length: > 64 } || value.RuleIds is { Length: > 64 } ||
            (value.Extensions ?? []).Any(text => text is null || text.Length > 64) ||
            (value.Folders ?? []).Any(text => string.IsNullOrWhiteSpace(text) || text.Length > 32768) ||
            (value.RuleIds ?? []).Any(text => text is null || text.Length > 256))
            throw Invalid("会话筛选或排序选项无效。");
        _ = ResultFilterRange.Normalize(value.Range);
        _ = ResultTextFilters.Copy(value.TextFilters);
        _ = ResultAnnotationFilters.Copy(value.AnnotationFilter, requireBoundary: true);
        IssueGroupFilter.Validate(value.IssueGroup, value.View);
        var allowed = request.SelectedRules.Select(rule => rule.Id).ToHashSet(StringComparer.Ordinal);
        if (request.Content is not null) allowed.Add("");
        if ((value.RuleIds ?? []).Any(id => !allowed.Contains(id))) throw Invalid("筛选引用了其他任务的规则。");
    }

    private void ValidateDirectory(ResultItem item, ScanRequest request)
    {
        if (!item.IsDirectory) return;
        var validNames = !request.RequireContentAndAnyRule && item.Provider == RuleSet.NameOnlyProvider &&
            request.Target != SearchTarget.Files && nameRules.Count > 0 && request.MinimumBytes is null &&
            request.MaximumBytes is null && request.Extensions.Length == 0 &&
            (request.Content is null && request.SelectedRules.All(rule => rule.NameOnly) || request.RuleRelation == RuleRelation.Any) &&
            item.RuleResults.Length == rules.Count && item.RuleResults.Select(rule => rule.RuleId).ToHashSet(StringComparer.Ordinal).SetEquals(rules) &&
            item.RuleResults.All(rule => nameRules.Contains(rule.RuleId) || rule.Match == MatchStatus.NotMatched);
        if (item.Size != 0 || item.MatchCount != 0 || item.Locations.Length != 0 || item.SourceHash is not null ||
            item.FileHashes is not null ||
            item.RuleResults.Any(rule => rule.MatchCount != 0 || !validNames && (rule.Match == MatchStatus.Matched || rule.CountComplete)) ||
            item.Match == MatchStatus.Matched && (item.Coverage != ReadCoverage.Complete ||
                !string.IsNullOrWhiteSpace(item.Reason) || item.RuleResults.Length != 0 && !validNames))
            throw Invalid("文件夹记录不能包含正文或文件计数结论。");
    }

    private static void ValidateHashes(ResultItem item)
    {
        if (item.FileHashes is null)
        {
            if (item.Provider == FileHashContract.Provider && item.Match != MatchStatus.Undetermined && item.Coverage == ReadCoverage.Complete)
                throw Invalid("完整文件校验记录缺少摘要。");
            return;
        }
        var hashes = FileHashContract.CopyValues(item.FileHashes);
        if (item.IsDirectory || item.Provider != FileHashContract.Provider || item.MatchCount != 0 || item.Locations.Length != 0 ||
            item.RuleResults.Any(rule => rule.MatchCount != 0 || rule.CountComplete != item.CountComplete ||
                (item.Match == MatchStatus.Undetermined ? rule.Match != MatchStatus.Undetermined : rule.Match == MatchStatus.Undetermined)) ||
            !FileHashContract.IsValue(item.SourceHash, FileHashAlgorithm.Sha256) ||
            hashes.Any(hash => hash.Algorithm == FileHashAlgorithm.Sha256 && !StringComparer.OrdinalIgnoreCase.Equals(hash.Value, item.SourceHash)) ||
            item.Match == MatchStatus.Undetermined && (item.Coverage == ReadCoverage.Complete || item.CountComplete) ||
            item.Match != MatchStatus.Undetermined && (item.Coverage != ReadCoverage.Complete || !item.CountComplete || !string.IsNullOrWhiteSpace(item.Reason)))
            throw Invalid("文件校验记录与摘要状态不一致。");
    }

    private static bool Hash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static InvalidDataException Invalid(string message) => new("会话记录无法载入：" + message);
}

