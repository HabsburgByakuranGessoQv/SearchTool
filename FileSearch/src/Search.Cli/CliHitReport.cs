using System.Globalization;
using System.Text.Json;
using Search.Client;
using Search.Contracts;

namespace Search.Cli;

internal static class CliHitReport
{
    internal const int MaximumRequestBytes = 16384;
    internal static CliCommand Parse(string[] args)
    {
        var data = CliCommand.DefaultDataDirectory; string? file = null; var limit = 1000;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 1; index < args.Length; index++)
        {
            var name = args[index];
            if (!seen.Add(name) || ++index >= args.Length) throw Invalid();
            var value = args[index];
            switch (name)
            {
                case "--data": data = LocalEndpoint.ValidateDataDirectory(value); break;
                case "--request": file = LocalEndpoint.ValidateDataDirectory(value); break;
                case "--limit":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 10000) throw Invalid();
                    break;
                default: throw Invalid();
            }
        }
        if (file is null) throw Invalid();
        return new("hits", data, null, null, null, 0, limit, ResultView.All, file);
    }

    internal static HitNavigationRequest Decode(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 2 or > MaximumRequestBytes) throw Invalid();
        if (bytes.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) bytes = bytes[3..];
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 3 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw Invalid();
        string[] allowed = ["jobId", "itemId", "sequence", "sourceHash", "provider", "ruleId", "layoutHash"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in root.EnumerateObject())
            if (!allowed.Contains(item.Name, StringComparer.Ordinal) || !seen.Add(item.Name)) throw Invalid();
        if (seen.Count != allowed.Length) throw Invalid();
        try
        {
            var request = new HitNavigationRequest(Text("jobId"), Text("itemId"), root.GetProperty("sequence").GetInt64(),
                Text("sourceHash"), Text("provider"), NullableText("ruleId"), null, false, 32, NullableText("layoutHash"));
            HitNavigationContract.Validate(request); return request;
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or OverflowException)
        { throw new ArgumentException("历史命中请求字段类型无效。", error); }
        string Text(string name) => root.GetProperty(name).GetString() ?? throw Invalid();
        string? NullableText(string name) => root.GetProperty(name).ValueKind == JsonValueKind.Null ? null : Text(name);
    }

    internal static async Task<int> RunAsync(HitNavigationRequest request, int limit,
        Func<HitNavigationRequest, CancellationToken, Task<HitNavigationResponse>> read, Action<object> write, CancellationToken token)
    {
        HitNavigationContract.Validate(request);
        if (request.CurrentRules || request.Cursor is not null || request.Backward || request.Anchor is not null || limit is < 1 or > 10000)
            throw Invalid();
        long? eligible = null; ReadCoverage? coverage = null; var count = 0;
        write(new { kind = "hit-report-start", request.JobId, request.ItemId, request.Sequence, request.RuleId,
            request.ExpectedSourceHash, request.ExpectedProvider, maximumHits = limit });
        while (true)
        {
            token.ThrowIfCancellationRequested();
            request = request with { PageSize = Math.Min(32, limit - count) };
            var response = await read(request, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            HitNavigationContract.Validate(response, request);
            if (response.ScanLayoutComparison != ScanLayoutComparison.Same)
            {
                write(new { kind = "hit-report-unavailable", response.ScanLayoutComparison,
                    message = "当前读取布局不能确认与原扫描相同，未将当前命中冒充历史位置。" });
                return 3;
            }
            if (eligible is { } fixedCount && response.EligibleCount != fixedCount ||
                coverage is { } fixedCoverage && response.Coverage != fixedCoverage ||
                response.HasNext && response.Locations.Length == 0)
                throw new InvalidDataException("命中清单分页身份或覆盖发生变化，未继续输出。");
            if (eligible is null)
            {
                eligible = response.EligibleCount; coverage = response.Coverage;
                write(new { kind = "hit-report-source", response.SourceHash, response.Provider, response.LayoutHash,
                    response.Coverage, response.EligibleCount, response.ScanLayoutComparison,
                    message = "部分读取只涵盖已提取文字，不代表原文件全部内容已检查。" });
            }
            foreach (var hit in response.Locations)
            { token.ThrowIfCancellationRequested(); write(new { kind = "hit", location = hit }); count++; }
            if (count > response.EligibleCount || !response.HasNext && count != response.EligibleCount)
                throw new InvalidDataException("命中清单总数与已遍历位置不一致，未报告完整导出。");
            if (!response.HasNext || count == limit)
            {
                write(new { kind = "hit-report-end", request.JobId, request.ItemId, request.Sequence, count,
                    truncated = response.HasNext, coverage });
                return response.HasNext ? 4 : 0;
            }
            var last = response.Locations[^1];
            request = request with { ExpectedLayoutHash = response.LayoutHash, Cursor = new(last.Offset, last.Length) };
        }
    }
    private static ArgumentException Invalid() => new("命中清单需要完整历史观察JSON；不接受当前规则重算、未知来源或自定义游标。");
}
