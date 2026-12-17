namespace Search.Infrastructure.Discovery;

internal static class ReparseSourceSpelling
{
    internal static bool IsDescendant(string scope, string path) => path.Length > scope.Length &&
        path.StartsWith(scope.EndsWith('\\') ? scope : scope + "\\", StringComparison.Ordinal);

    // No normalization that could silently change the named source object.
    internal static string[] Components(string path, bool allowRoot = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length is < 3 or > 32700 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path[3..].IndexOfAny(['/', ':', '*', '?', '"', '<', '>', '|']) >= 0 || path.Any(char.IsControl)) throw Invalid();
        if (path.Length == 3 && allowRoot) return [];
        var parts = path[3..].Split('\\');
        if (parts.Length > 128) throw Invalid();
        foreach (var part in parts)
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                !WellFormed(part)) throw Invalid();
        return parts;
    }

    internal static string PhysicalDevice(string mapping)
    {
        const string prefix = @"\Device\HarddiskVolume";
        if (mapping is null || !mapping.StartsWith(prefix, StringComparison.Ordinal) ||
            mapping.Length <= prefix.Length || mapping.Length > prefix.Length + 10 ||
            mapping[prefix.Length..].Any(character => !char.IsAsciiDigit(character))) throw Invalid();
        return mapping;
    }

    private static bool WellFormed(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (!char.IsSurrogate(text[index])) continue;
            if (!char.IsHighSurrogate(text[index]) || ++index >= text.Length || !char.IsLowSurrogate(text[index])) return false;
        }
        return true;
    }

    private static ArgumentException Invalid() => new("链接来源需为本机普通磁盘的完整路径；不接受路径别名或未知映射。");
}
