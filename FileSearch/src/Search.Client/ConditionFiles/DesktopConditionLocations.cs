using Search.Contracts;

namespace Search.Client.ConditionFiles;

internal sealed class DesktopConditionLocationException(string message, Exception? inner = null) : IOException(message, inner);

internal static class DesktopConditionLocations
{
    internal static async Task<ScanRequest> ResolveAsync(ScanRequest request, DynamicLocationDefinition definition,
        ConditionLocationSpelling? spelling, string applicationFolder, string workingDirectory,
        string? within, string[] protectedPaths, string dataDirectory, CancellationToken token,
        PersistentLocationFilter[]? publicGroups = null)
    {
        token.ThrowIfCancellationRequested();
        var access = new ConditionLocationAccess(within, [..protectedPaths, dataDirectory], applicationFolder);
        var live = DynamicLocationDefinition.Copy(definition);
        var lines = spelling?.Copy();
        var roots = lines is null ? request.Roots : Expand(lines.RootsText, lines.LiteralRoots, access);
        var excluded = lines is null ? request.ExcludedRoots : Expand(lines.ExcludedText, lines.LiteralExcluded, access);
        roots = roots.Select(CheckPath).ToArray();
        excluded = excluded.Select(CheckPath).ToArray();

        var sources = live.Enabled ? live.Sources : [];
        var expression = live.Mixed is { Enabled: true } mixed ? mixed.Expression : null;
        var definitions = live.Segmented is { Enabled: true } own ? new[] { own } : [];
        if (publicGroups is { Length: > 0 })
        {
            request = PersistentLocationFilters.Apply(request with { Roots = roots, ExcludedRoots = excluded }, publicGroups);
            var checkedRoots = roots.ToHashSet(StringComparer.Ordinal);
            var checkedExcluded = excluded.ToHashSet(StringComparer.Ordinal);
            roots = request.Roots.Select(path => checkedRoots.Contains(path) ? path : CheckPath(path)).ToArray();
            excluded = request.ExcludedRoots.Select(path => checkedExcluded.Contains(path) ? path : CheckPath(path)).ToArray();
            sources = sources.Concat(publicGroups.SelectMany(group => group.DynamicSources)).Distinct(StringComparer.Ordinal).ToArray();
            expression = PersistentLocationFilters.MixedExpression(publicGroups, expression, live.FolderMode);
            definitions = definitions.Concat(publicGroups.Select(group => group.Segmented).OfType<DynamicSegmentedLocation>()
                .Where(segment => segment.Enabled)).ToArray();
        }
        if (sources.Length > LocationListReader.MaximumSources || definitions.Length > SegmentedLocationResolver.MaximumDefinitions)
            throw new ArgumentException("启用的动态清单或分段定义合计超过限制，未采用部分范围。");
        if (request.ResultScope is not null && (sources.Length != 0 || expression is not null || definitions.Length != 0))
            throw new ArgumentException("结果内查找不能同时展开磁盘位置。");
        LocationRangeListResult? read = null;
        if (sources.Length != 0 || expression is not null)
        {
            try { read = await LocationListReader.ReadCombinedRangesAsync(sources, expression, live.FolderMode, access, token).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new DesktopConditionLocationException("未开始查找，无法读取动态位置清单。请检查文件是否存在、是否可读。", error);
            }
            if (read.Issues.Length != 0)
                throw new DesktopConditionLocationException("未开始查找，请修正动态位置清单。" +
                    string.Join("；", read.Issues.Take(5).Select(issue => $"第{issue.Line}行：{issue.Reason}")));
        }
        var segmented = definitions.Length == 0 ? [] : await SegmentedLocationResolver.ResolveManyAsync(
            definitions.Select(segment => (segment.Anchor, segment.Segments)).ToArray(), token, access).ConfigureAwait(false);
        var included = roots.Concat(read?.Included ?? []).Concat(segmented).Distinct(StringComparer.Ordinal).ToArray();
        var omitted = excluded.Concat(read?.Excluded ?? []).Concat(protectedPaths).Distinct(StringComparer.Ordinal).ToArray();
        token.ThrowIfCancellationRequested();
        if (included.Length == 0 && request.ResultScope is null || included.Length > ScanPathTextContract.MaximumRoots || omitted.Length > 256)
            throw new ArgumentException("展开后查找位置为空或位置数量超过限制，未采用部分范围。");
        return request with { Roots = included, ExcludedRoots = omitted,
            FolderFilter = FolderPathFilterContract.Combine(request.FolderFilter, [read?.FolderFilter]) };

        string CheckPath(string path) => CheckedPath(path, workingDirectory, access);
    }

    internal static async Task<LocationRangeListResult> PreviewAsync(string? expression, FolderExpressionMode mode,
        ConditionLocationSpelling? locations, string applicationFolder, string workingDirectory, string? within,
        string[] protectedPaths, string dataDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var access = new ConditionLocationAccess(within, [..protectedPaths, dataDirectory], applicationFolder);
        if (locations is not null)
        {
            var lines = locations.Copy();
            var excluded = Expand(lines.ExcludedText, lines.LiteralExcluded, access)
                .Select(path => CheckedPath(path, workingDirectory, access)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            token.ThrowIfCancellationRequested();
            return new([], excluded, []);
        }
        var value = await LocationListReader.ReadCombinedRangesAsync([], expression, mode, access, token).ConfigureAwait(false);
        if (value.Issues.Length != 0)
            throw new DesktopConditionLocationException("未采用任何部分范围：\n" + string.Join("\n", value.Issues.Take(5)
                .Select(issue => $"{issue.SourcePath}，第{issue.Line}项/行：{issue.Reason}")));
        return value;
    }

    private static string[] Expand(string text, string[]? literals, ConditionLocationAccess access)
    {
        var literal = (literals ?? []).ToHashSet(StringComparer.Ordinal);
        var result = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => literal.Contains(line) || !string.IsNullOrWhiteSpace(line))
            .SelectMany(line => literal.Contains(line) ? [line] : access.Expand(line.Trim()))
            .Take(ScanPathTextContract.MaximumRoots + 1).ToArray();
        if (result.Length > ScanPathTextContract.MaximumRoots)
            throw new ArgumentException("展开后的位置数量超过限制，未采用部分范围。");
        return result;
    }

    private static string CheckedPath(string path, string workingDirectory, ConditionLocationAccess access)
    {
        if (!Path.IsPathFullyQualified(path) && Path.IsPathRooted(path))
            throw new ArgumentException("位置请使用明确的本机磁盘路径。");
        var full = Path.IsPathFullyQualified(path) ? path : Path.GetFullPath(path, workingDirectory);
        full = ScanPathInput.ConcretePath(full);
        access.Check(full);
        return LocalPath.ValidateSource(full);
    }
}
