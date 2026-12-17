namespace Search.Contracts;

/// <summary>Joint results have no single source selected for replay.</summary>
public static class UnselectedContentSource
{
    public const string Provider = "deep:unselected-v1";
    public const string RejectedProvider = "deep:rejected-v1";
    public static bool IsJoint(string? provider) => provider is Provider or RejectedProvider;
    public static void Validate(ResultItem item)
    {
        if (!IsJoint(item.Provider)) return;
        var rejected = item.Provider == RejectedProvider;
        if (rejected && item.JointContentRejection is null ||
            item.Match != (rejected ? MatchStatus.NotMatched : MatchStatus.Undetermined) || item.Coverage != ReadCoverage.Partial ||
            item.MatchCount != 0 || item.CountComplete || item.SourceHash is not null || item.ScanLayoutIdentity is not null ||
            item.SelectedContentSource is not null || item.IsDirectory || item.ArchiveMember is not null || item.MailAttachment is not null ||
            item.FileHashes is not null || item.MetadataMatches is not null || item.DeferredSearch is not null || item.Recheck is not null ||
            item.Locations is not { Length: 0 } || item.RuleResults is not { Length: <= 64 } ||
            item.RuleResults.Any(rule => rule is null || rule.Match != MatchStatus.Undetermined || rule.MatchCount != 0 || rule.CountComplete) ||
            string.IsNullOrWhiteSpace(item.Reason))
            throw new ArgumentException("未选定文字来源的记录不能携带确定计数、坐标或命中结论。");
    }
}
