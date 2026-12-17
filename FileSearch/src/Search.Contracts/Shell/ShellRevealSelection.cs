namespace Search.Contracts;

/// <summary>A bounded selection whose items have the same immediate parent.</summary>
public static class ShellRevealSelection
{
    public const int MaximumItems = 100;

    public static string[] Validate(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? parent = null;
        foreach (var path in paths)
        {
            if (result.Count == MaximumItems) throw new ArgumentException("一次最多定位100项。");
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (path.Length > 32760 || path.Contains('\0') || !Path.IsPathFullyQualified(path) ||
                path.StartsWith(@"\\", StringComparison.Ordinal) || path.Length < 3 ||
                !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':'))
                throw new ArgumentException("请选择本机的完整文件或文件夹路径。");
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var directory = Path.GetDirectoryName(full);
            if (directory is null || result.Count > 0 && !StringComparer.Ordinal.Equals(parent, directory))
                throw new ArgumentException("批量定位的项目必须位于同一文件夹。");
            if (!seen.Add(full)) throw new ArgumentException("定位列表包含重复项目。");
            parent = directory;
            result.Add(full);
        }
        if (result.Count == 0) throw new ArgumentException("请先选择文件或文件夹。");
        return result.ToArray();
    }
}
