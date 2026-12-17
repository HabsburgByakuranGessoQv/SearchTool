using System.Text.Json.Serialization;

namespace Search.Contracts;

public enum IssueGroup { Partial = 1, Unreadable = 2, NotScanned = 3, Other = 4,
    AccessBlocked = 5, SourceMissing = 6, UnsupportedFormat = 7, UnknownReadFailure = 8 }

public static class IssueGroupFilter
{
    public static string Label(IssueGroup group) => group switch
    {
        IssueGroup.Partial => "读取不完整", IssueGroup.Unreadable => "无法读取",
        IssueGroup.NotScanned => "未检查", IssueGroup.Other => "其他问题",
        IssueGroup.AccessBlocked => "无法访问", IssueGroup.SourceMissing => "文件或位置不存在",
        IssueGroup.UnsupportedFormat => "不支持的格式", IssueGroup.UnknownReadFailure => "无法读取（原因未知）",
        _ => throw new ArgumentException("问题分类无效。")
    };

    public static bool IsFailureDetail(IssueGroup? group) => group is IssueGroup.AccessBlocked or IssueGroup.SourceMissing
        or IssueGroup.UnsupportedFormat or IssueGroup.UnknownReadFailure;

    public static void Validate(IssueGroup? group, ResultView view)
    {
        if (group is { } value && (!Enum.IsDefined(value) || view != ResultView.Issues))
            throw new ArgumentException("问题分类与结果范围不一致，请重新选择。");
    }

    public static bool Contains(ResultItem item, IssueGroup group)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!Enum.IsDefined(group) || !Enum.IsDefined(item.Coverage) || !Enum.IsDefined(item.Match)) return false;
        if (item.Coverage == ReadCoverage.Excluded) return false;
        var issue = item.Match == MatchStatus.Undetermined || item.Coverage is not (ReadCoverage.Complete or ReadCoverage.Deferred) || HasReason(item.Reason);
        if (!issue) return false;
        if (IsFailureDetail(group))
            return item.Coverage == ReadCoverage.Unreadable && (group switch
            {
                IssueGroup.AccessBlocked => item.FailureKind == ContentReadFailureKind.AccessBlocked,
                IssueGroup.SourceMissing => item.FailureKind == ContentReadFailureKind.SourceMissing,
                IssueGroup.UnsupportedFormat => item.FailureKind == ContentReadFailureKind.UnsupportedFormat,
                IssueGroup.UnknownReadFailure => item.FailureKind is null,
                _ => false
            });
        return group == (item.Coverage switch
        {
            ReadCoverage.Partial => IssueGroup.Partial, ReadCoverage.Unreadable => IssueGroup.Unreadable,
            ReadCoverage.NotScanned => IssueGroup.NotScanned, _ => IssueGroup.Other
        });
    }

    private static bool HasReason(string? reason)
    {
        if (reason is null) return false;
        foreach (var character in reason)
        {
            if (character != ' ') return true;
        }
        return false;
    }
}

public sealed record IssueGroupsRequest([property: JsonRequired] string JobId, long? Boundary = null)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(JobId) || JobId.Length > 256 || !PreviewLayoutContract.WellFormed(JobId) || Boundary < 0)
            throw new ArgumentException("问题结果范围无效，请重新选择任务。");
    }
}

public sealed record IssueGroupsResult([property: JsonRequired] string JobId, [property: JsonRequired] long Boundary,
    [property: JsonRequired] long Partial, [property: JsonRequired] long Unreadable,
    [property: JsonRequired] long NotScanned, [property: JsonRequired] long Other)
{
    [JsonRequired]
    public ReadFailureCounts? ReadFailures { get; init; }

    public void Validate(IssueGroupsRequest request)
    {
        request.Validate();
        if (JobId != request.JobId || Boundary < 0 || request.Boundary is { } expected && Boundary != expected ||
            Partial < 0 || Unreadable < 0 || NotScanned < 0 || Other < 0 ||
            Partial > long.MaxValue - Unreadable || Partial + Unreadable > long.MaxValue - NotScanned ||
            Partial + Unreadable + NotScanned > long.MaxValue - Other ||
            Partial + Unreadable + NotScanned + Other > Boundary)
            throw new ArgumentException("问题结果统计无法确认，请重新读取。");
        if (ReadFailures is not { } counts || counts.AccessBlocked < 0 || counts.SourceMissing < 0 ||
            counts.UnsupportedFormat < 0 || counts.Unknown < 0 || counts.AccessBlocked > Unreadable ||
            counts.SourceMissing > Unreadable - counts.AccessBlocked ||
            counts.UnsupportedFormat > Unreadable - counts.AccessBlocked - counts.SourceMissing ||
            counts.Unknown != Unreadable - counts.AccessBlocked - counts.SourceMissing - counts.UnsupportedFormat)
            throw new ArgumentException("读取原因统计与问题数量不一致，请重新读取。");
    }
}

public sealed record ReadFailureCounts([property: JsonRequired] long AccessBlocked,
    [property: JsonRequired] long SourceMissing, [property: JsonRequired] long UnsupportedFormat,
    [property: JsonRequired] long Unknown);
