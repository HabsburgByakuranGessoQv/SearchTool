using System.Runtime.InteropServices;

namespace Search.Client;

public static class LocalPath
{
    public static string Validate(string path) => ValidateCore(path, source: false);
    internal static string ValidateSource(string path) => ValidateCore(path, source: true);

    private static string ValidateCore(string path, bool source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var spelling = path.Replace('/', '\\');
        if (spelling.StartsWith(@"\\", StringComparison.Ordinal) || spelling.StartsWith(@"\??\", StringComparison.Ordinal) ||
            spelling.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) Invalid();
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!OperatingSystem.IsWindows()) return full;
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(full)) Invalid();
        EnsureLocalDrive(full, new HashSet<string>(StringComparer.OrdinalIgnoreCase), source);
        if (source) InspectSourceAncestors(full, LocalSourceEntryAttributes.Read);
        else InspectAncestors(full);
        return full;
    }
    private static void InspectAncestors(string full) => InspectAncestors(full, File.GetAttributes);
    private static void InspectAncestors(string full, Func<string, FileAttributes> inspect)
        => InspectPath(full, inspect, false);
    internal static void InspectSourceAncestors(string full, Func<string, FileAttributes> inspect)
        => InspectPath(full, inspect, true);
    private static void InspectPath(string full, Func<string, FileAttributes> inspect, bool enumerated)
    {
        var current = Path.GetPathRoot(full)!;
        if (!Inspect(current, false)) return;
        foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (!Inspect(current, enumerated)) return;
        }
        bool Inspect(string path, bool entry)
        {
            try
            {
                var attributes = inspect(path);
                if ((attributes & (FileAttributes.Offline | (FileAttributes)0x00400000)) != 0 ||
                    entry && ((uint)attributes & 0x00040000) != 0)
                    throw new ArgumentException("所选位置尚未在本机完整可用，请选择本机文件或文件夹。");
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("所选位置包含链接，请选择本机的实际文件或文件夹。");
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
    }
    private static void EnsureLocalDrive(string full, HashSet<string> seen, bool source)
    {
        if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\' || !seen.Add(full[..2]) || seen.Count > 8) Invalid();
        var buffer = new char[32768];
        var length = QueryDosDevice(full[..2], buffer, (uint)buffer.Length);
        if (length == 0) Invalid();
        var end = Array.IndexOf(buffer, '\0', 0, (int)length);
        var target = new string(buffer, 0, end < 0 ? (int)length : end);
        if (target.StartsWith(@"\??\", StringComparison.Ordinal) || target.StartsWith(@"\DosDevices\", StringComparison.Ordinal))
        {
            var alias = target[(target.StartsWith(@"\??\", StringComparison.Ordinal) ? 4 : 12)..];
            EnsureLocalDrive(alias, seen, source);
            if (source) InspectSourceAncestors(alias, LocalSourceEntryAttributes.Read); else InspectAncestors(alias);
            return;
        }
        if (!target.StartsWith(@"\Device\Harddisk", StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith(@"\Device\Ramdisk", StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith(@"\Device\Floppy", StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith(@"\Device\CdRom", StringComparison.OrdinalIgnoreCase)) Invalid();
    }
    internal static bool IsLocalDriveRoot(string full) => ClassifyDrive(full, QueryTarget, InspectAncestors);

    internal static bool ClassifyDrive(string full, Func<string, string?> query, Action<string> inspect) =>
        Classify(full, new HashSet<string>(StringComparer.OrdinalIgnoreCase), query, inspect);

    private static bool Classify(string full, HashSet<string> seen, Func<string, string?> query, Action<string> inspect)
    {
        if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\' ||
            !seen.Add(full[..2]) || seen.Count > 8) throw new IOException("无法确认本机磁盘位置。");
        var target = query(full[..2]);
        if (string.IsNullOrEmpty(target)) throw new IOException("无法读取完整的本机磁盘列表，请重试。");
        if (target.StartsWith(@"\Device\Mup", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(@"\Device\LanmanRedirector", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(@"\Device\WebDavRedirector", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(@"\Device\DfsClient", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(@"\Device\Rdbss", StringComparison.OrdinalIgnoreCase)) return false;
        if (target.StartsWith(@"\??\", StringComparison.Ordinal) || target.StartsWith(@"\DosDevices\", StringComparison.Ordinal))
        {
            var alias = target[(target.StartsWith(@"\??\", StringComparison.Ordinal) ? 4 : 12)..];
            if (alias.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) return false;
            if (!Classify(alias, seen, query, inspect)) return false;
            inspect(alias);
            return true;
        }
        if (target.StartsWith(@"\Device\Harddisk", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(@"\Device\Ramdisk", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(@"\Device\Floppy", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(@"\Device\CdRom", StringComparison.OrdinalIgnoreCase)) return true;
        throw new IOException("无法确认全部磁盘的位置，请选择具体的本机磁盘。");
    }
    private static string? QueryTarget(string drive)
    {
        var buffer = new char[32768];
        var length = QueryDosDevice(drive, buffer, (uint)buffer.Length);
        if (length == 0) return null;
        var end = Array.IndexOf(buffer, '\0', 0, (int)length);
        return new string(buffer, 0, end < 0 ? (int)length : end);
    }
    private static void Invalid() => throw new ArgumentException("请选择本机的实际文件或文件夹。");
    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string name, [Out] char[] target, uint capacity);
}
