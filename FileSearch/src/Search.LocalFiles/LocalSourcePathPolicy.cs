using System.Runtime.InteropServices;

namespace Search.Infrastructure.Files;

/// <summary>Validates local device mappings before touching paths and never follows reparse sources.</summary>
public static class LocalSourcePathPolicy
{
    // RECALL_ON_DATA_ACCESS means the contents or directory entries are not fully local.
    internal static bool RequiresRecall(FileAttributes attributes) =>
        (attributes & (FileAttributes.Offline | (FileAttributes)0x00400000)) != 0;
    internal static void RequireLocalContent(FileAttributes attributes)
    {
        if (RequiresRecall(attributes)) throw new IOException("文件尚未在本机完整可用，未读取。");
    }
    public static string Validate(string path) => Validate(path, QueryDevice, File.GetAttributes);

    // Use directory-entry attributes for explicit scan roots and historical rechecks.
    internal static string ValidateEnumerated(string path) =>
        Validate(path, QueryDevice, EnumeratedAttributes, attributesAreEnumerated: true);

    // Device lookup and metadata probes are injectable only to prove rejection ordering without mapping drives.
    internal static string Validate(string path, Func<string, string?> deviceLookup, Func<string, FileAttributes> inspect,
        bool attributesAreEnumerated = false)
    {
        ArgumentNullException.ThrowIfNull(deviceLookup);
        ArgumentNullException.ThrowIfNull(inspect);
        var full = LocalSpelling(path);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ValidateDrive(full, seen, deviceLookup, inspect, attributesAreEnumerated);
        InspectAncestors(full, inspect, attributesAreEnumerated);
        return full;
    }

    private static string LocalSpelling(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var spelling = path.Replace('/', '\\');
        if (spelling.StartsWith(@"\\", StringComparison.Ordinal) ||
            spelling.StartsWith(@"\??\", StringComparison.Ordinal) ||
            spelling.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择本机磁盘中的文件或文件夹。", nameof(path));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\')
            throw new ArgumentException("请选择本机磁盘中的文件或文件夹。", nameof(path));
        return full;
    }

    private static void ValidateDrive(string full, HashSet<string> seen, Func<string, string?> lookup, Func<string, FileAttributes> inspect,
        bool attributesAreEnumerated)
    {
        var drive = full[..2];
        if (!seen.Add(drive) || seen.Count > 8)
            throw new LocalSourcePathException("无法确认所选位置，请选择本机普通文件或文件夹。");
        var target = lookup(drive);
        if (target is null)
            throw new LocalSourcePathException("所选磁盘不可用，请选择可用的本机位置。");
        if (target.StartsWith(@"\??\", StringComparison.Ordinal) || target.StartsWith(@"\DosDevices\", StringComparison.Ordinal))
        {
            var prefix = target.StartsWith(@"\??\", StringComparison.Ordinal) ? @"\??\" : @"\DosDevices\";
            var alias = LocalSpelling(target[prefix.Length..]);
            ValidateDrive(alias, seen, lookup, inspect, attributesAreEnumerated);
            InspectAncestors(alias, inspect, attributesAreEnumerated);
            return;
        }
        // Unknown redirectors are rejected before a file or directory handle can resolve their target.
        if (!target.StartsWith(@"\Device\Harddisk", StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith(@"\Device\CdRom", StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith(@"\Device\Floppy", StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith(@"\Device\Ramdisk", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择本机磁盘中的文件或文件夹。", nameof(full));
    }

    private static void InspectAncestors(string full, Func<string, FileAttributes> inspect, bool attributesAreEnumerated)
    {
        var current = full[..3];
        if (!Inspect(current, inspect, false)) return;
        foreach (var component in full[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            if (!Inspect(current, inspect, attributesAreEnumerated)) return;
        }
    }

    private static bool Inspect(string path, Func<string, FileAttributes> inspect, bool attributesAreEnumerated)
    {
        FileAttributes attributes;
        try { attributes = inspect(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if (RequiresRecall(attributes) || attributesAreEnumerated && ((uint)attributes & 0x00040000) != 0)
            throw new LocalSourcePathException("所选位置尚未在本机完整可用，未读取。");
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new LocalSourcePathException("所选位置包含链接，请选择本机普通文件或文件夹。");
        return true;
    }

    private static FileAttributes EnumeratedAttributes(string path)
    {
        if (path.Length == 3) return File.GetAttributes(path);
        if (Path.GetFileName(path).IndexOfAny(['*', '?']) >= 0)
            throw new ArgumentException("请选择具体的文件或文件夹。", nameof(path));
        var nativePath = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;
        var handle = FindFirstFileW(nativePath, out var data);
        if (handle == new IntPtr(-1))
        {
            var code = Marshal.GetLastWin32Error();
            if (code == 2) throw new FileNotFoundException("文件不存在。", path);
            if (code == 3) throw new DirectoryNotFoundException("所在文件夹不存在。");
            if (code == 5) throw new UnauthorizedAccessException("无法访问所选位置。");
            throw new IOException("无法检查所选位置。", new System.ComponentModel.Win32Exception(code));
        }
        try { return (FileAttributes)data.Attributes; }
        finally { _ = FindClose(handle); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint SizeHigh, SizeLow, Reserved0, Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string name, out FindData data);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr handle);

    private static string? QueryDevice(string drive)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("此功能需要Windows本机磁盘。");
        var buffer = new char[32768];
        var length = QueryDosDeviceW(drive, buffer, (uint)buffer.Length);
        if (length == 0) return null;
        var end = Array.IndexOf(buffer, '\0', 0, (int)length);
        return new string(buffer, 0, end < 0 ? (int)length : end);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string name, [Out] char[] target, uint capacity);
}

internal sealed class LocalSourcePathException(string message) : IOException(message);
