using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;

namespace Search.Application;

/// <summary>Pure, conservative comparison policy. It neither queries nor changes live files or stored results.</summary>
public static class ScanComparisonEvaluator
{
    private const int MaximumRequestBytes = 512 * 1024;

    public static ScanComparisonContext Capture(JobInfo earlier, long earlierBoundary, JobInfo later, long laterBoundary)
    {
        var left = Stamp(earlier, earlierBoundary);
        var right = Stamp(later, laterBoundary);
        if (left.JobId == right.JobId) throw new ArgumentException("请选择两条不同的扫描记录。");
        if (left.Started > right.Started) throw new ArgumentException("请按扫描开始时间选择前次和后次记录。");
        return new(left, right);
    }

    private static ScanComparisonStamp Stamp(JobInfo job, long boundary)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (!Id(job.Id) || boundary < 0 || boundary > job.LastSequence || job.Started == default ||
            !Enum.IsDefined(job.Status) || job.Finished < job.Started)
            throw new ArgumentException("扫描记录或固定边界无效。");
        var request = RequestSnapshot.Copy(job.Request);
        ScanPathTextContract.ValidateRequest(request);
        if (request.Roots.Length > ScanPathTextContract.MaximumRoots || request.ExcludedRoots.Length > 256 || request.Extensions.Length > 256 ||
            (request.ResultScope is null ? request.Roots.Length == 0 : request.Roots.Length != 0) ||
            request.Roots.Concat(request.ExcludedRoots).Any(path => !PathText(path)) ||
            !Enum.IsDefined(request.Target) || !Enum.IsDefined(request.RuleRelation) || !Enum.IsDefined(request.NameScope))
            throw new ArgumentException("历史查找范围无效。");
        if (!FileDateRange.IsValid(request)) throw new ArgumentException("历史记录缺少有效的冻结日期范围。");
        // Exact path spelling is intentional: Windows can contain case-sensitive directories.
        // A different spelling conservatively loses confirmation, never merges two distinct files.
        var locationsHash = Hash(new
        {
            request.Roots, request.ExcludedRoots, request.IncludeSubfolders, request.ResultScope, request.Target
        });
        // Only resource scheduling and optional presentation/count work are ignored.
        // All matching/read options, rule contents and resolved date bounds remain in the hash.
        var conditions = request with
        {
            Roots = [], ExcludedRoots = [], ResultScope = null, IncludeSubfolders = true, Target = SearchTarget.Files,
            Execution = null, MatchContext = null, DeferMatchCounts = false
        };
        return new(job.Id, boundary, job.Started, job.Finished, job.Status, locationsHash, Hash(conditions));
    }

    public static ScanComparisonDecision Evaluate(ScanComparisonContext context, ResultItem? earlier, ResultItem? later)
    {
        ScanComparisonDecisions.ValidateContext(context);
        ValidateItem(earlier, context.Earlier); ValidateItem(later, context.Later);
        return ScanComparisonDecisions.Evaluate(context,
            earlier is null ? null : ScanComparisonQueryContract.Observation(earlier),
            later is null ? null : ScanComparisonQueryContract.Observation(later));
    }

    // Exact opaque member names and ordinal are only a pairing key. Changed container bytes
    // still prevent confirmation; duplicate names and ordinary display-path collisions stay distinct.
    public static string LocationKey(ResultItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Path is not { Length: > 0 and <= 32767 } || !PreviewLayoutContract.WellFormed(item.Path) ||
            item.Path.Contains('\0') || item.ArchiveMember is not null && item.MailAttachment is not null)
            throw new ArgumentException("观察位置无法确认。");
        if (item.ArchiveMember is { } member)
        {
            member = ArchiveMemberContract.Copy(member);
            if (item.IsDirectory || item.Path != member.ContainerPath || item.Size != member.UncompressedSize ||
                item.Id != ArchiveMemberContract.ResultId(member)) throw new ArgumentException("压缩包观察身份不一致。");
            return JsonSerializer.Serialize(new object[] { member.Route is null ? "archive" : "archive-compound", member.ContainerPath, member.EntryIndex, member.EntryName }, Protocol.Json);
        }
        if (item.MailAttachment is not null)
        {
            var attachment = MailAttachmentContract.CopyResult(item);
            return JsonSerializer.Serialize(new object[] { "mail", attachment.MessagePath, attachment.PartIndex, attachment.Name }, Protocol.Json);
        }
        return JsonSerializer.Serialize(new object[] { item.IsDirectory ? "folder" : "file", item.Path }, Protocol.Json);
    }

    private static void ValidateItem(ResultItem? item, ScanComparisonStamp stamp)
    {
        if (item is null) return;
        if (item.JobId != stamp.JobId || !Id(item.Id) || item.Sequence <= 0 || item.Sequence > stamp.Boundary ||
            item.Size < 0 || item.MatchCount < 0 || !Enum.IsDefined(item.Match) || !Enum.IsDefined(item.Coverage) ||
            item.Provider is not null && (item.Provider.Length > 128 || !PreviewLayoutContract.WellFormed(item.Provider)) ||
            item.SourceHash is not null && !HashValue(item.SourceHash))
            throw new ArgumentException("观察不属于已固定的扫描边界。");
        if (item.Recheck is { } recheck && (recheck.ObservedAt < stamp.Started || recheck.FromSequence <= 0 ||
            recheck.FromSequence >= item.Sequence || !Enum.IsDefined(recheck.SourceRelation)))
            throw new ArgumentException("重新检查时间或原观察身份无效。");
        _ = LocationKey(item);
    }
    private static bool Id(string? value) => value is { Length: > 0 and <= 256 } &&
        PreviewLayoutContract.WellFormed(value) && !value.Any(char.IsControl) && !string.IsNullOrWhiteSpace(value);
    private static bool PathText(string? value) => value is { Length: > 0 and <= 32767 } &&
        !value.Contains('\0') && Path.IsPathFullyQualified(value) && !value.StartsWith(@"\\", StringComparison.Ordinal);
    private static bool HashValue(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static string Hash<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Protocol.Json);
        if (bytes.Length > MaximumRequestBytes) throw new ArgumentException("扫描对照条件超过容量。");
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}

