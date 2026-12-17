using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Search.Application;

namespace Search.Infrastructure.Discovery;

/// <summary>Use directory-specific Windows case policy; unknown policy never merges differently cased paths.</summary>
internal sealed class WindowsPathSemantics(Func<string, bool?>? caseSensitivity = null)
{
    private const uint MetadataOpenFlags = 0x02000000 | 0x00200000 | 0x00100000; // Directory, no-follow, no recall.
    private readonly Dictionary<string, bool?> caseSensitive = new(StringComparer.Ordinal);

    public string Normalize(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!OperatingSystem.IsWindows()) return full;
        var buffer = new StringBuilder(32768);
        using var handle = CreateFileW(full, 0, 0x7, IntPtr.Zero, 3, MetadataOpenFlags, IntPtr.Zero);
        var length = handle.IsInvalid ? 0 : GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length > 0 && length < buffer.Capacity)
        {
            full = buffer.ToString();
            if (full.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) full = @"\\" + full[8..];
            else if (full.StartsWith(@"\\?\", StringComparison.Ordinal) && full.Length > 5 && full[5] == ':') full = full[4..];
            return Path.TrimEndingDirectorySeparator(full);
        }
        buffer.Clear();
        length = GetLongPathNameW(full, buffer, (uint)buffer.Capacity);
        if (length > 0 && length < buffer.Capacity)
            full = Path.TrimEndingDirectorySeparator(buffer.ToString());
        // Drive-letter spelling is not a directory-entry case distinction.
        if (full.Length >= 2 && full[1] == ':') full = char.ToUpperInvariant(full[0]) + full[1..];
        return full;
    }

    public bool Same(string? left, string right) => left is not null &&
        Components(left, right, requireSameLength: true);

    public bool Within(string path, string parent) => Components(path, parent, requireSameLength: false);

    public bool WithinExclusion(string path, string parent) => Components(path, parent, requireSameLength: false, failOnUnknown: true);

    public bool IsExcluded(string path, IReadOnlyList<string> exclusions)
    {
        var uncertain = false;
        foreach (var parent in exclusions)
        {
            try { if (WithinExclusion(path, parent)) return true; }
            catch (InvalidExclusionPathException) { uncertain = true; }
        }
        if (uncertain) throw new InvalidExclusionPathException();
        return false;
    }

    private bool Components(string path, string parent, bool requireSameLength, bool failOnUnknown = false)
    {
        if (string.Equals(path, parent, StringComparison.Ordinal)) return true;
        if (!requireSameLength && parent.Length > 0 && Path.IsPathFullyQualified(parent) && path.Length > parent.Length &&
            path.StartsWith(parent, StringComparison.Ordinal) &&
            (parent[^1] == Path.DirectorySeparatorChar || path[parent.Length] == Path.DirectorySeparatorChar)) return true;
        var childRoot = Path.GetPathRoot(path) ?? "";
        var parentRoot = Path.GetPathRoot(parent) ?? "";
        if (!string.Equals(childRoot, parentRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return false;
        var childParts = path[childRoot.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var parentParts = parent[parentRoot.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (childParts.Length < parentParts.Length || (requireSameLength && childParts.Length != parentParts.Length))
            return false;
        var directory = parentRoot;
        for (var index = 0; index < parentParts.Length; index++)
        {
            if (!string.Equals(childParts[index], parentParts[index], StringComparison.Ordinal))
            {
                if (!string.Equals(childParts[index], parentParts[index], StringComparison.OrdinalIgnoreCase)) return false;
                var sensitive = IsCaseSensitive(directory, refresh: failOnUnknown);
                if (sensitive is null && failOnUnknown)
                {
                    for (var remaining = index + 1; remaining < parentParts.Length; remaining++)
                        if (!string.Equals(childParts[remaining], parentParts[remaining], StringComparison.OrdinalIgnoreCase)) return false;
                    throw new InvalidExclusionPathException();
                }
                if (sensitive is not false) return false;
            }
            directory = Path.Combine(directory, parentParts[index]);
        }
        return true;
    }

    private bool? IsCaseSensitive(string directory, bool refresh)
    {
        if (!refresh && caseSensitive.TryGetValue(directory, out var known)) return known;
        if (caseSensitivity is not null)
        {
            var observed = caseSensitivity(directory);
            if (!refresh) caseSensitive[directory] = observed;
            return observed;
        }
        if (!OperatingSystem.IsWindows()) return true;
        using var handle = CreateFileW(directory, 0x80, 0x7, IntPtr.Zero, 3, MetadataOpenFlags, IntPtr.Zero);
        bool? value = null;
        if (!handle.IsInvalid && GetFileInformationByHandleEx(handle, 23, out var information, sizeof(uint)))
            value = (information.Flags & 1) != 0;
        if (!refresh) caseSensitive[directory] = value;
        return value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CaseSensitiveInformation { public uint Flags; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string shortPath, StringBuilder longPath, uint bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint bufferLength, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share,
        IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
        out CaseSensitiveInformation information, int size);
}
