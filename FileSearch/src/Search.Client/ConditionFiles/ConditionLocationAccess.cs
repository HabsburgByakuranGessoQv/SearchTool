using Microsoft.Win32.SafeHandles;

namespace Search.Client.ConditionFiles;

internal sealed class ConditionLocationAccess(string? within, string[] protectedPaths, string applicationFolder)
{
    internal string[] Expand(string text) => ScanPathInput.ExpandMany(text, Environment.GetLogicalDrives, LocalPath.IsLocalDriveRoot, applicationFolder);

    internal void Check(string path)
    {
        var full = ScanPathInput.ConcretePath(path);
        if (within is not null && !Contains(within, full, StringComparison.Ordinal) ||
            protectedPaths.Any(parent => Contains(parent, full, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("动态位置或间接清单超出当前允许范围。");
    }

    internal void CheckOpened(string path, SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows()) return;
        var actual = LocalEndpoint.CanonicalName(handle);
        if (actual is null || !string.Equals(actual, path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("动态位置不使用链接、别名或映射路径。");
        Check(actual);
    }

    private static bool Contains(string parent, string path, StringComparison comparison) =>
        string.Equals(parent, path, comparison) || path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, comparison);
}
