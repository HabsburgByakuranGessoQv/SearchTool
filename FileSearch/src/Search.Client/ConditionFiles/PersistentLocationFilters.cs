using System.Text.Json.Serialization;
using Search.Client;
using Search.Contracts;

namespace Search.Client.ConditionFiles;

// Desktop-owned convenience only. Requests retain concrete paths, never a live group reference.
internal sealed record PersistentLocationFilter([property: JsonRequired] string Id, [property: JsonRequired] string Name,
    [property: JsonRequired] bool Enabled, [property: JsonRequired] string[] Included, [property: JsonRequired] string[] Excluded)
{
    public FolderPathFilter? FolderFilter { get; init; }
    public string[] DynamicSources { get; init; } = [];
    public DynamicSegmentedLocation? Segmented { get; init; }
    public string? MixedExpression { get; init; }
}

internal static class PersistentLocationFilters
{
    internal const int MaximumGroups = 32;
    internal const int MaximumPaths = 256;
    internal const int MaximumName = 80;

    internal static PersistentLocationFilter[] Copy(IEnumerable<PersistentLocationFilter> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var result = new List<PersistentLocationFilter>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = 0;
        var dynamicCount = 0;
        var segmentedCount = 0;
        foreach (var value in source)
        {
            if (value is null || result.Count == MaximumGroups || !Guid.TryParseExact(value.Id, "N", out var id) ||
                id == Guid.Empty || id.ToString("N") != value.Id || !ids.Add(value.Id))
                throw new ArgumentException("公共位置过滤组的标识重复、无效或超过32组。");
            var name = value.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > MaximumName || name.Any(char.IsControl) ||
                !PreviewLayoutContract.WellFormed(name) || !names.Add(name))
                throw new ArgumentException("过滤组名称需为1至80个字符，且不能重复。");
            var included = CopyPaths(value.Included, ScanPathTextContract.MaximumRoots, ref paths);
            var excluded = CopyPaths(value.Excluded, 256, ref paths);
            var folder = FolderPathFilterContract.CopySingle(value.FolderFilter);
            var dynamicPaths = DynamicLocationDefinition.Copy(new(false, value.DynamicSources)).Sources;
            var segmented = DynamicSegmentedLocation.Copy(value.Segmented);
            var mixed = value.MixedExpression;
            if (mixed is not null) _ = Search.Client.LocationListReader.PrepareExpression(mixed, FolderExpressionMode.Boolean);
            if (segmented is not null && ++segmentedCount > Search.Client.SegmentedLocationResolver.MaximumDefinitions)
                throw new ArgumentException("全部公共组最多保存8组分段定义。");
            dynamicCount += dynamicPaths.Length;
            if (dynamicCount > 32) throw new ArgumentException("全部公共组最多定义32份动态清单。");
            if (included.Length + excluded.Length + dynamicPaths.Length == 0 && folder is null && segmented is null && mixed is null)
                throw new ArgumentException("过滤组至少需要一个位置、所在目录条件或动态清单。");
            result.Add(new(value.Id, name, value.Enabled, included, excluded) { FolderFilter = folder, DynamicSources = dynamicPaths, Segmented = segmented, MixedExpression = mixed });
        }
        _ = FolderPathFilterContract.Combine(null, result.Where(value => value.Enabled).Select(value => value.FolderFilter));
        return result.ToArray();
    }

    internal static string[] DynamicSources(IEnumerable<PersistentLocationFilter> groups) => Copy(groups)
        .Where(group => group.Enabled).SelectMany(group => group.DynamicSources).Distinct(StringComparer.Ordinal).ToArray();

    internal static DynamicSegmentedLocation[] SegmentedDefinitions(IEnumerable<PersistentLocationFilter> groups) => Copy(groups)
        .Where(group => group.Enabled && group.Segmented is { Enabled: true }).Select(group => group.Segmented!).ToArray();

    internal static string? MixedExpression(IEnumerable<PersistentLocationFilter> groups, string? own, FolderExpressionMode mode)
    {
        var expressions = Copy(groups).Where(group => group.Enabled && group.MixedExpression is not null)
            .Select(group => group.MixedExpression!).ToList();
        if (own is not null) expressions.Insert(0, own);
        if (expressions.Count == 0) return null;
        // Keep original quoting; the shared reader parses all definitions in ONE
        // session, retaining global source/root/filter limits and duplicate detection.
        var expression = string.Join("\n", expressions);
        _ = Search.Client.LocationListReader.PrepareExpression(expression, mode);
        return expression;
    }

    // Static projection only. The desktop must resolve DynamicSources at its explicit
    // start/preview boundary before submitting a request; this method never reads lists.
    internal static ScanRequest Apply(ScanRequest request, IEnumerable<PersistentLocationFilter> groups)
    {
        ArgumentNullException.ThrowIfNull(request);
        var copy = Copy(groups);
        var current = 0;
        var roots = CopyPaths(request.Roots, ScanPathTextContract.MaximumRoots, ref current, combinedLimit: 512);
        var excluded = CopyPaths(request.ExcludedRoots, 256, ref current, combinedLimit: 512);
        if (request.ResultScope is not null && roots.Length != 0)
            throw new ArgumentException("结果范围不能同时包含新的磁盘位置。");
        // A frozen result scope must never silently grow to include other disk files.
        var mergedRoots = request.ResultScope is null
            ? roots.Concat(copy.Where(value => value.Enabled).SelectMany(value => value.Included)).Distinct(StringComparer.Ordinal).ToArray()
            : roots;
        var mergedExcluded = excluded.Concat(copy.Where(value => value.Enabled).SelectMany(value => value.Excluded))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (mergedRoots.Length > ScanPathTextContract.MaximumRoots || mergedExcluded.Length > 256)
            throw new ArgumentException($"本次条件与启用的公共过滤组合计超过{ScanPathTextContract.MaximumRoots}个查找位置或256个不查位置。");
        var folderFilter = FolderPathFilterContract.Combine(request.FolderFilter,
            copy.Where(value => value.Enabled).Select(value => value.FolderFilter));
        return request with { Roots = mergedRoots, ExcludedRoots = mergedExcluded, FolderFilter = folderFilter };
    }

    internal static string ConcretePath(string value) => ScanPathInput.ConcretePath(value);

    private static string[] CopyPaths(string[]? source, int limit, ref int total, int combinedLimit = MaximumPaths)
    {
        if (source is null || source.Length > limit || total > combinedLimit - source.Length)
            throw new ArgumentException("公共位置过滤组的位置数量超过限制。");
        total += source.Length;
        return source.Select(ConcretePath).Distinct(StringComparer.Ordinal).ToArray();
    }
}

