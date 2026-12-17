namespace Search.Contracts;

/// <summary>Bounded, flat Shell selection; unrelated directories are never silently merged.</summary>
public static class ShellMenuSelection
{
    public const int MaximumItems = 64;

    public static string[] Validate(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? parent = null;
        foreach (var path in paths)
        {
            if (result.Count == MaximumItems) throw new ArgumentException("系统菜单每次最多选择64项。");
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (path.Length > 32760 || path.Contains('\0') || !Path.IsPathFullyQualified(path) ||
                path.StartsWith(@"\\", StringComparison.Ordinal) || path.Length < 3 ||
                !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':'))
                throw new ArgumentException("系统菜单仅接受本机完整路径。");
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!seen.Add(full)) throw new ArgumentException("系统菜单选择包含重复或大小写歧义路径。");
            var directory = Path.GetDirectoryName(full);
            if (result.Count > 0 && (directory is null || parent is null || !StringComparer.Ordinal.Equals(parent, directory)))
                throw new ArgumentException("系统更多菜单的多选项目必须位于同一文件夹；跨文件夹请使用常用操作或分别选择。");
            parent ??= directory;
            result.Add(full);
        }
        if (result.Count == 0) throw new ArgumentException("请先选择文件或文件夹。");
        return result.ToArray();
    }
}

