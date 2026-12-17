namespace Search.Client;

/// <summary>Resolve afresh at an explicit operation boundary. Never retain a live reference in a running request.</summary>
public static class DynamicLocationListResolver
{
    public static Task<LocationRangeListResult> ResolveAsync(IEnumerable<string> sources,
        IEnumerable<string> included, IEnumerable<string> excluded, CancellationToken token = default,
        Search.Contracts.FolderExpressionMode folderMode = Search.Contracts.FolderExpressionMode.PlainText)
        => ResolveCombinedAsync(sources, null, included, excluded, token, folderMode);

    public static async Task<LocationRangeListResult> ResolveCombinedAsync(IEnumerable<string> sources, string? expression,
        IEnumerable<string> included, IEnumerable<string> excluded, CancellationToken token = default,
        Search.Contracts.FolderExpressionMode folderMode = Search.Contracts.FolderExpressionMode.PlainText)
    {
        token.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(folderMode)) throw new ArgumentException("未知动态目录模式。");
        // Freeze caller input before the first await; no UI-owned collection survives into asynchronous work.
        var baseIncluded = Copy(included, Search.Contracts.ScanPathTextContract.MaximumRoots);
        var baseExcluded = Copy(excluded, 256);
        var resolved = await LocationListReader.ReadCombinedRangesAsync(sources, expression, folderMode, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (resolved.Issues.Length != 0)
            throw new IOException("动态位置清单未采用，扫描范围不完整：" + Environment.NewLine +
                string.Join(Environment.NewLine, resolved.Issues.Take(5).Select(issue =>
                    $"{issue.SourcePath}，第{issue.Line}行：{issue.Reason}")));
        return new(Copy(baseIncluded.Concat(resolved.Included), Search.Contracts.ScanPathTextContract.MaximumRoots),
            Copy(baseExcluded.Concat(resolved.Excluded), 256), [])
        { Sources = resolved.Sources.ToArray(), FolderFilter = Search.Contracts.FolderPathFilterContract.Copy(resolved.FolderFilter) };
    }

    private static string[] Copy(IEnumerable<string> paths, int maximum)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var result = new List<string>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        var observed = 0;
        foreach (var path in paths)
        {
            // Bound work even for duplicate-heavy or accidentally infinite input enumerations.
            if (++observed > maximum * 2) throw new ArgumentException("位置数量超过限制。");
            var full = LocalPath.Validate(path);
            if (!seen.Add(full)) continue;
            if (result.Count == maximum) throw new ArgumentException($"本次合计超过{maximum}个位置，未采用动态清单。");
            result.Add(full);
        }
        return result.ToArray();
    }
}
