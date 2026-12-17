using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Search.Client;

namespace Search.Client.ConditionFiles;

internal static class ExportTargetPolicy
{
    internal static void ValidateCopy(string target, string? dataDirectory, string applicationDirectory)
    {
        var path = LocalPath.Validate(target);
        var roots = dataDirectory is null ? new[] { applicationDirectory } : new[] { applicationDirectory, dataDirectory };
        var actualTarget = File.Exists(path) ? Resolve(path) : Path.Combine(Resolve(Path.GetDirectoryName(path)!), Path.GetFileName(path));
        foreach (var root in roots)
        {
            var actualRoot = Path.TrimEndingDirectorySeparator(Resolve(LocalPath.Validate(root)));
            var prefix = Path.EndsInDirectorySeparator(actualRoot) ? actualRoot : actualRoot + Path.DirectorySeparatorChar;
            if (actualTarget.Equals(actualRoot, StringComparison.OrdinalIgnoreCase) || actualTarget.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new IOException("请选择软件及数据目录以外的位置。");
        }
    }

    public static void Validate(string target, IEnumerable<string> sourceRoots, string dataDirectory, string applicationDirectory)
    {
        var roots = sourceRoots.ToArray();
        var path = LocalPath.Validate(target);
        if (Directory.Exists(path)) throw new IOException("请选择导出文件的名称，不能替换文件夹。");
        static bool Within(string value, string parent)
        {
            parent = Path.TrimEndingDirectorySeparator(parent);
            var prefix = Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar;
            return value.Equals(parent, StringComparison.OrdinalIgnoreCase) || value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        if (Within(path, Path.GetFullPath(dataDirectory)) || Within(path, Path.GetFullPath(applicationDirectory)) ||
            File.Exists(path) && roots.Any(root => Within(path, Path.GetFullPath(root))))
            throw new IOException("导出位置与源文件或软件数据重合，请另选一个文件名或位置。");
        var exists = File.Exists(path);
        var actualTarget = exists ? Resolve(path) : Path.Combine(Resolve(Path.GetDirectoryName(path)!), Path.GetFileName(path));
        if (Within(actualTarget, Resolve(LocalPath.Validate(dataDirectory))) ||
            Within(actualTarget, Resolve(LocalPath.Validate(applicationDirectory))) ||
            exists && roots.Any(root => Within(actualTarget, Resolve(LocalPath.Validate(root)))))
            throw new IOException("导出位置与源文件或软件数据重合，请另选一个文件名或位置。");
    }

    private static string Resolve(string path)
    {
        using var handle = CreateFile(@"\\?\" + path, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("无法确认导出位置，请检查文件夹和权限。", new Win32Exception(Marshal.GetLastWin32Error()));
        if (!GetFileInformationByHandle(handle, out var info) || ((FileAttributes)info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("无法确认导出位置，请选择实际文件或文件夹。");
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 1);
        if (length == 0 || length >= buffer.Capacity || !buffer.ToString().StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            throw new IOException("无法确认导出位置，请检查文件夹和权限。");
        return buffer.ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, AccessTime, WriteTime;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder buffer, uint capacity, uint flags);
}
