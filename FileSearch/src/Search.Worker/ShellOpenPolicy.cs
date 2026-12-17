namespace Search.Worker;

internal static class ShellOpenPolicy
{
    internal static void Validate(string action, string path, bool isDirectory)
    {
        if (action is not ("open" or "openAssociated") || isDirectory) return;
        var name = Path.GetFileName(path).TrimEnd(' ', '.');
        var extension = Path.GetExtension(name);
        if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".scf", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".url", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".website", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".rdp", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".application", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".appref-ms", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".search-ms", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".searchconnector-ms", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".library-ms", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".osdx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("无法直接打开此类文件，请选择其他打开方式。");
    }
}
