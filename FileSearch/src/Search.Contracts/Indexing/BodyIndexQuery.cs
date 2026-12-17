using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

public sealed record BodyIndexQueryCommand(string RequestId, ScanRequest Request);
public sealed record BodyIndexQueryGeneration(string IndexId, string GenerationId);
public sealed record BodyIndexQueryRow(string Path, MatchStatus Match, ReadCoverage Coverage, long MatchCount,
    bool CountComplete, string? Reason);
public sealed record BodyIndexQueryResult(string RequestId, BodyIndexQueryGeneration[] Indexes, DateTimeOffset CheckedUtc,
    long Processed, long Matches, long Issues, long Undetermined, BodyIndexQueryRow[] Rows, bool HasMore);

public static class BodyIndexQueryContract
{
    public const int MaximumSources = 10000;
    public const int MaximumRows = 200;
    public const int MaximumRequestBytes = 256 * 1024;
    public const long MaximumSourceBytes = 256L * 1024 * 1024;
    public const long MaximumPresentationBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions StrictJson = new(Protocol.Json)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static BodyIndexQueryCommand Copy(BodyIndexQueryCommand value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!BodyIndexDefinitionContract.Id(value.RequestId) || value.Request is null)
            throw new ArgumentException("输入预查标识或条件无效。");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value.Request, Protocol.Json);
        if (bytes.Length > MaximumRequestBytes) throw new ArgumentException("预查条件超过容量，请使用正式扫描。");
        var request = JsonSerializer.Deserialize<ScanRequest>(bytes, StrictJson) ?? throw new ArgumentException("预查条件无效。");
        if (request.Target != SearchTarget.Files || request.ResultScope is not null || request.SearchArchives || request.ExpandCompoundTar || request.SearchMailAttachments ||
            request.SelectedRules is not { Length: 0 } || request.RequireContentAndAnyRule || request.DeferMatchCounts ||
            request.ProcessingStrategy != SearchProcessingStrategy.Immediate || request.IsRuleTrial)
            throw new ArgumentException("输入预查只支持普通文件、即时计数的临时词语；其他条件请使用正式扫描。");
        return new(value.RequestId, request);
    }

    public static BodyIndexQueryCommand Read(JsonElement value)
    {
        if (value.GetRawText().Length > MaximumRequestBytes || value.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("输入预查请求无效或过大。");
        CheckUnique(value, 0);
        var names = value.EnumerateObject().Select(property => property.Name).ToArray();
        if (!names.Order(StringComparer.Ordinal).SequenceEqual(new[] { "request", "requestId" }))
            throw new ArgumentException("输入预查字段不完整或未知。");
        return Copy(value.Deserialize<BodyIndexQueryCommand>(StrictJson) ?? throw new ArgumentException("输入预查请求无效。"));
    }
    private static void CheckUnique(JsonElement value, int depth)
    {
        if (depth > 24) throw new ArgumentException("预查条件嵌套过深。");
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new ArgumentException("预查条件包含重复字段。");
                CheckUnique(property.Value, depth + 1);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) CheckUnique(item, depth + 1);
    }
    public static void Validate(BodyIndexQueryResult value)
    {
        if (value is null || !BodyIndexDefinitionContract.Id(value.RequestId) || value.Indexes is not { Length: > 0 and <= 8 } ||
            value.Indexes.Any(item => item is null || !BodyIndexDefinitionContract.Id(item.IndexId) || !BodyIndexDefinitionContract.Id(item.GenerationId)) ||
            value.Indexes.Select(item => item.IndexId).Distinct(StringComparer.Ordinal).Count() != value.Indexes.Length ||
            value.CheckedUtc == default || value.CheckedUtc.Offset != TimeSpan.Zero || value.Processed is < 0 or > MaximumSources ||
            value.Matches < 0 || value.Matches > value.Processed || value.Issues < 0 || value.Issues > value.Processed ||
            value.Undetermined < 0 || value.Undetermined > value.Processed || value.Rows is null || value.Rows.Length > MaximumRows ||
            value.Rows.Length > value.Processed) throw new ArgumentException("输入预查结果无法确认。");
        long bytes = 0;
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in value.Rows)
        {
            if (row is null || row.Path is not { Length: > 0 and <= 32767 } || !PreviewLayoutContract.WellFormed(row.Path) ||
                !paths.Add(row.Path) || !Enum.IsDefined(row.Match) || !Enum.IsDefined(row.Coverage) || row.MatchCount < 0 ||
                row.Reason is not null && (row.Reason.Length > 240 || !PreviewLayoutContract.WellFormed(row.Reason)))
                throw new ArgumentException("预查条目无法确认。");
            bytes += 256L + 2L * (row.Path.Length + (row.Reason?.Length ?? 0));
            if (bytes > MaximumPresentationBytes) throw new ArgumentException("预查结果超过显示容量。");
        }
    }
}

