namespace Search.Contracts;

// These are comparisons of saved observations, never assertions about the current filesystem.
public enum ScanComparisonChange { NewMatch, StillMatched, NoLongerMatched, StillNotMatched, Undetermined }
public enum ScanComparisonReason
{
    LocationsDiffer, ConditionsDiffer, ScanNotFinished, ObservationTimesOverlap,
    EarlierObservationMissing, LaterObservationMissing, EarlierReadIncomplete, LaterReadIncomplete,
    EarlierSourceUnavailable, LaterSourceUnavailable, SourceChangedDuringRead,
    ReaderIdentityUnconfirmed, ContainerVersionChanged, RetiredObservation
}
public sealed record ScanComparisonStamp(string JobId, long Boundary, DateTimeOffset Started,
    DateTimeOffset? Finished, JobStatus Status, string LocationsHash, string ConditionsHash);
public sealed record ScanComparisonContext(ScanComparisonStamp Earlier, ScanComparisonStamp Later);
public sealed record ScanComparisonDecision(ScanComparisonChange Change, bool Confirmed, ScanComparisonReason[] Reasons);

public static class ScanComparisonText
{
    public static string Change(ScanComparisonChange change) => change switch
    {
        ScanComparisonChange.NewMatch => "新增命中",
        ScanComparisonChange.StillMatched => "仍有命中",
        ScanComparisonChange.NoLongerMatched => "未再发现",
        ScanComparisonChange.StillNotMatched => "两次均未命中",
        _ => "无法确定"
    };
    public static string Reason(ScanComparisonReason reason) => reason switch
    {
        ScanComparisonReason.LocationsDiffer => "两次查找的位置或范围不同。",
        ScanComparisonReason.ConditionsDiffer => "两次冻结的查找条件不同。",
        ScanComparisonReason.ScanNotFinished => "至少一次扫描尚未完整结束。",
        ScanComparisonReason.ObservationTimesOverlap => "两次观察的时间范围重叠或无法确认先后。",
        ScanComparisonReason.EarlierObservationMissing => "前次没有对应观察，不能确认这是新出现的命中。",
        ScanComparisonReason.LaterObservationMissing => "后次没有对应观察。删除、改名、未枚举或范围不可用尚不能区分，不等于已消失。",
        ScanComparisonReason.EarlierReadIncomplete => "前次对应项目未完整检查。",
        ScanComparisonReason.LaterReadIncomplete => "后次对应项目未完整检查。",
        ScanComparisonReason.EarlierSourceUnavailable => "前次重新检查时来源不可用，不据此认定文件已删除。",
        ScanComparisonReason.LaterSourceUnavailable => "后次重新检查时来源不可用，不据此认定文件已删除。",
        ScanComparisonReason.SourceChangedDuringRead => "读取期间来源发生变化，不能确认变化结论。",
        ScanComparisonReason.ReaderIdentityUnconfirmed => "两次读取方式不同或缺少读取身份。",
        ScanComparisonReason.ContainerVersionChanged => "容器版本改变，不能仅凭同名和成员顺序认定为同一内部项目。",
        ScanComparisonReason.RetiredObservation => "内部项目已退出当前结果，不等于其内容已消失。",
        _ => "比较依据无法确认。"
    };
}

