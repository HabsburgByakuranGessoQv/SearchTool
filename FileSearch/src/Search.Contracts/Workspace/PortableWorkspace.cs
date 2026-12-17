using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

public enum PortableWorkspaceKind { Session, Workspace }
public enum PortableResultRole { Snapshot, History, Dependency }

// Portable records retain their original identities. They must be imported into
// an isolated staging area; they never authorize replacing a live job or file.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableWorkspaceHeader(
    [property: JsonRequired] int Format,
    [property: JsonRequired] PortableWorkspaceKind Kind,
    [property: JsonRequired] string Id,
    [property: JsonRequired] DateTimeOffset SavedAt,
    [property: JsonRequired] int SessionCount,
    [property: JsonRequired] string ActiveJobId)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PortableSearchGroup[]? SearchGroups { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableWorkspaceSession(
    [property: JsonRequired] JobInfo Job,
    [property: JsonRequired] long Boundary,
    [property: JsonRequired] ResultScopeKind SelectionKind,
    [property: JsonRequired] PageRequest Query,
    [property: JsonRequired] long RecordCount,
    [property: JsonRequired] long IncludedCount,
    [property: JsonRequired] bool IncludeHistory,
    [property: JsonRequired] JsonElement? View)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? AnnotationBoundary { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableWorkspaceResult(
    [property: JsonRequired] PortableResultRole Role,
    [property: JsonRequired] ResultItem Item)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ResultAnnotationEntry? Annotation { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableWorkspaceSeal(
    [property: JsonRequired] int Sessions,
    [property: JsonRequired] long Records,
    [property: JsonRequired] long IncludedResults,
    [property: JsonRequired] string Sha256);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableWorkspaceRecord
{
    [JsonRequired] public string Kind { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PortableWorkspaceHeader? Header { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PortableWorkspaceSession? Session { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PortableWorkspaceResult? Result { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PortableWorkspaceSeal? Seal { get; init; }
}

// This receipt establishes byte integrity and structural counts only. The
// staging store must additionally validate references, uniqueness, conditions,
// and presentation state before it publishes any imported session.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortableWorkspaceReceipt(
    [property: JsonRequired] PortableWorkspaceHeader Header, [property: JsonRequired] int Sessions,
    [property: JsonRequired] long Records, [property: JsonRequired] long IncludedResults,
    [property: JsonRequired] long Bytes, [property: JsonRequired] string Sha256);

public static class PortableWorkspaceContract
{
    public const int Format = 24;
    public const int LegacyMailPresentationFormat = 24;
    public const int LinkedDriveRootFormat = 23;
    public const int LargeRootFormat = 22;
    public const int LargeFuzzyFormat = 21;
    public const int CompoundTarRequestFormat = 20;
    public const int Protocol147FuzzyFormat = 19;
    public const int ExpandedFuzzyFormat = Protocol147FuzzyFormat;
    public const int FailureGroupFormat = 18;
    public const int FailureKindFormat = 17;
    public const int IssueGroupFormat = 16;
    public const int CompoundTarRouteFormat = 15;
    public const int LinkedScanRequestFormat = 14;
    public const int LinkedFileSourceFormat = 13;
    public const int FileListSourceFormat = 12;
    public const int ConverterReaderRequestFormat = 11;
    public const int ConverterContentSourceFormat = 10;
    public const int FilterReaderRequestFormat = 9;
    public const int FilterContentSourceFormat = 8;
    public const int DeepRequestFormat = 7;
    public const int JointRejectionDecisionFormat = 6;
    public const int JointContentRejectionFormat = 5;
    public const int SelectedContentSourceFormat = 4;
    public const int MaximumSessions = 32;
    public const long MaximumRecords = 1_000_000;
    public const long MaximumBytes = 1024L * 1024 * 1024;
    public const int MaximumRecordBytes = 4 * 1024 * 1024;
    public const int MaximumViewBytes = 2 * 1024 * 1024;

    public static void ValidateHeader(PortableWorkspaceHeader value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Format is < 1 or > Format || !Enum.IsDefined(value.Kind) ||
            !Guid.TryParseExact(value.Id, "N", out var id) || id == Guid.Empty ||
            value.SessionCount is < 1 or > MaximumSessions ||
            value.Kind == PortableWorkspaceKind.Session && value.SessionCount != 1 ||
            !Identifier(value.ActiveJobId) || value.SavedAt == default)
            throw Invalid("文件头无效或版本不受支持。");
        if (value.SearchGroups is not null)
        {
            if (value.Format < 3) throw Invalid("旧格式不能携带未声明的搜索归属。");
            if (value.SearchGroups.Length is < 1 or > MaximumSessions ||
                value.SearchGroups.Any(group => group?.Tasks is not { Length: > 0 and <= MaximumSessions }))
                throw Invalid("搜索归属分组数量无效。");
            var jobs = value.SearchGroups.SelectMany(group => group?.Tasks ?? []).Select(task => task?.JobId ?? "").ToArray();
            if (jobs.Length != value.SessionCount || !jobs.Contains(value.ActiveJobId, StringComparer.Ordinal))
                throw Invalid("搜索归属与保存任务数量不一致。");
            _ = PortableSearchHistory.Copy(value.SearchGroups, jobs);
        }
    }

    public static void ValidateSession(PortableWorkspaceSession value, int format = 3)
    {
        ArgumentNullException.ThrowIfNull(value);
        var job = value.Job;
        if (job is null || !Identifier(job.Id) || !Identifier(job.CommandId) || job.Request is null ||
            !Enum.IsDefined(job.Status) || job.Started == default || job.Finished < job.Started ||
            job.Processed < 0 || job.Discovered < 0 || job.Matches < 0 || job.Matches > job.Processed ||
            job.Issues < 0 || job.Issues > job.Processed || job.Undetermined < 0 || job.Undetermined > job.Processed ||
            job.LastSequence < 0 || value.Boundary < 0 || value.Boundary > job.LastSequence ||
            !Enum.IsDefined(value.SelectionKind) || value.Query is not { } query ||
            query.JobId != job.Id || query.Boundary != value.Boundary ||
            value.RecordCount is < 0 or > MaximumRecords || value.IncludedCount < 0 ||
            value.IncludedCount > value.RecordCount || value.IncludedCount > job.Processed ||
            value.Boundary == 0 && value.RecordCount != 0 ||
            value.View is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null) })
            throw Invalid("会话身份、范围或计数无效。");
        if (value.View is { ValueKind: JsonValueKind.Object } view &&
            System.Text.Encoding.UTF8.GetByteCount(view.GetRawText()) > MaximumViewBytes)
            throw Invalid("会话视图过大。");
        if (format is < 1 or > Format) throw Invalid("会话载荷版本不受支持。");
        if (value.Job.Request.Roots is null || value.Job.Request.Roots.Length > ScanPathTextContract.MaximumRoots)
            throw Invalid("便携会话的查找位置缺失或超过限制。");
        if (format < LargeRootFormat && value.Job.Request.Roots.Length > ScanPathTextContract.LegacyMaximumRoots)
            throw Invalid("旧便携格式不能携带超过原版本限制的查找位置。");
        if (format < ExpandedFuzzyFormat)
        {
            bool exceeded;
            try { exceeded = LegacyFuzzyBudget.Exceeded(value.Job.Request); }
            catch (ArgumentException) { throw Invalid("会话中的规则条件无效。"); }
            if (exceeded) throw Invalid("旧便携格式不能携带超过旧限制的近似条件。");
        }
        if (format < LargeFuzzyFormat)
        {
            bool exceeded;
            try { exceeded = LegacyFuzzyBudget.Exceeded147(value.Job.Request); }
            catch (ArgumentException) { throw Invalid("会话中的规则条件无效。"); }
            if (exceeded) throw Invalid("此便携格式不能携带超过原版本限制的近似条件。");
        }
        try
        {
            if (LegacyFuzzyBudget.ExceededExpanded(value.Job.Request))
                throw Invalid("便携会话中的近似条件数量超过限制。");
        }
        catch (ArgumentException) { throw Invalid("会话中的规则条件无效。"); }
        IssueGroupFilter.Validate(query.IssueGroup, query.View);
        if (value.SelectionKind == ResultScopeKind.All && query.IssueGroup is not null)
            throw Invalid("全部范围不能附带问题分类筛选。");
        if (query.IssueGroup is not null && format < IssueGroupFormat)
            throw Invalid("旧便携版本不能携带问题分类筛选。");
        if (IssueGroupFilter.IsFailureDetail(query.IssueGroup) && format < FailureGroupFormat)
            throw Invalid("旧便携版本不能携带读取原因筛选。");
        LinkedScanSelectionContract.ValidateScope(value.Job.Request);
        if (format < LinkedDriveRootFormat && LinkedScanSelectionContract.HasDriveRoot(value.Job.Request.LinkedScan))
            throw Invalid("旧便携版本不能携带磁盘根目录链接范围。");
        if (value.Job.Request.ExpandCompoundTar && (!value.Job.Request.SearchArchives || value.Job.Request.ResultScope is not null))
            throw Invalid("复合压缩包扫描条件无效。");
        if (value.Job.Request.ExpandCompoundTar && format < CompoundTarRequestFormat)
            throw Invalid("旧便携版本不能携带复合压缩包扫描条件。");
        if (value.Job.Request.LinkedScan is not null && format < LinkedScanRequestFormat)
            throw Invalid("旧便携版本不能携带链接扫描范围与预算。");
        if (ReferenceFileListSourceContract.Has(value.Job.Request) && format < FileListSourceFormat)
            throw Invalid("旧格式不能携带FILELIST来源快照。");
        if (value.Job.Request.CompressedDocumentMode == CompressedDocumentReadMode.Deep && format < DeepRequestFormat)
            throw Invalid("旧格式不能携带Deep查找语义。");
        ConverterReaderSelectionContract.ValidateScope(value.Job.Request);
        if (value.Job.Request.ConverterReaders is not null && format < ConverterReaderRequestFormat)
            throw Invalid("旧便携版本不能携带转换器请求选择。");
        if (value.Job.Request.FilterReaders is not null && format < FilterReaderRequestFormat)
            throw Invalid("旧格式不能携带IFilter模块选择。");
        FilterReaderSelectionContract.ValidateScope(value.Job.Request);
        PortableAnnotations.ValidateSession(value);
    }

    public static void ValidateResult(PortableWorkspaceResult value, PortableWorkspaceSession session, int format = 3)
    {
        ArgumentNullException.ThrowIfNull(value);
        var item = value.Item;
        if (!Enum.IsDefined(value.Role) || value.Role == PortableResultRole.History && !session.IncludeHistory ||
            item is null || !Identifier(item.Id) || item.JobId != session.Job.Id ||
            item.Sequence <= 0 || item.Sequence > session.Boundary || item.Path is not { Length: > 0 and <= 32768 } ||
            !PreviewLayoutContract.WellFormed(item.Path) || item.Path.Contains('\0') ||
            item.Size < 0 || item.MatchCount < 0 || !Enum.IsDefined(item.Match) || !Enum.IsDefined(item.Coverage) ||
            item.Locations is null || item.RuleResults is null ||
            item.Recheck is { } recheck && (recheck.FromSequence <= 0 || recheck.FromSequence >= item.Sequence))
            throw Invalid("会话结果的身份、版本或范围无效。");
        if (format is < 1 or > Format) throw Invalid("结果载荷版本不受支持。");
        if (item.LegacyMailName)
        {
            if (format < LegacyMailPresentationFormat) throw Invalid("旧便携版本不能携带历史邮件名称语义。");
            try { _ = MailAttachmentContract.CopyResult(item); }
            catch (ArgumentException error) { throw Invalid("历史邮件名称无效：" + error.Message); }
        }
        if (!ContentReadFailureContract.IsValid(item) || item.FailureKind is not null && format < FailureKindFormat)
            throw Invalid("结果原因与读取状态或版本不一致。");
        if (value.Role == PortableResultRole.Snapshot && session.SelectionKind == ResultScopeKind.Filtered &&
            session.Query.IssueGroup is { } group && !IssueGroupFilter.Contains(item, group))
            throw Invalid("保存结果不属于声明的问题分类。");
        if (item.Provider == UnselectedContentSource.RejectedProvider && format < JointRejectionDecisionFormat)
            throw Invalid("旧格式不能携带双来源整体拒绝结论。");
        if (item.JointContentRejection is { } proof)
        {
            if (format < JointContentRejectionFormat) throw Invalid("旧格式不能携带联合拒绝证明。");
            try { _ = JointContentRejectionCodec.Write(proof); }
            catch (ArgumentException error) { throw Invalid("联合拒绝证明容量或字段无效：" + error.Message); }
        }
        if (item.SelectedContentSource is not null && format < SelectedContentSourceFormat)
            throw Invalid("旧格式不能携带未声明的文字来源路线。");
        if (item.LinkedSource is not null && format < LinkedFileSourceFormat)
            throw Invalid("旧便携格式不能携带链接文件来源。");
        if (item.LinkedSource is { } linked && format < LinkedDriveRootFormat && LinkedFileSourceContract.IsDriveRoot(linked.ScopePath))
            throw Invalid("旧便携版本不能携带磁盘根目录链接来源。");
        if (item.ArchiveMember?.Route is not null)
        {
            if (format < CompoundTarRouteFormat) throw Invalid("旧便携格式不能携带复合压缩包展开路线。");
            try
            {
                var member = ArchiveMemberContract.Copy(item.ArchiveMember);
                if (item.MailAttachment is not null || item.IsDirectory || item.Path != member.ContainerPath ||
                    item.Size != member.UncompressedSize || item.Id != ArchiveMemberContract.ResultId(member) ||
                    ArchiveMemberContract.Describe(member).Name.Length == 0)
                    throw Invalid("复合压缩包成员与结果身份不一致。");
            }
            catch (ArgumentException error) { throw Invalid("复合压缩包成员无效：" + error.Message); }
        }
        if (item.SelectedContentSource?.Converter is not null && format < ConverterContentSourceFormat)
            throw Invalid("旧便携格式不能声明外部转换器来源。");
        if (item.SelectedContentSource?.Filter is not null && format < FilterContentSourceFormat)
            throw Invalid("旧格式不能携带IFilter文字来源身份。");
        try { SelectedContentSourceContract.Validate(item); }
        catch (ArgumentException error) { throw Invalid("文字来源路线无效：" + error.Message); }
        PortableAnnotations.ValidateRecord(value, session);
    }

    internal static bool Identifier(string? value) => value is { Length: > 0 and <= 256 } &&
        !string.IsNullOrWhiteSpace(value) && PreviewLayoutContract.WellFormed(value) && !value.Contains('\0');
    internal static InvalidDataException Invalid(string message) => new("会话/工作区文件：" + message);
}

