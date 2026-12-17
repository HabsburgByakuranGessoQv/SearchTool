using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Search.Client;

public static partial class SegmentedLocationResolver
{
    private static SafeFileHandle? PinDirectory(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        // Keep this directory from being renamed or removed while enumerating its path.
        const uint flags = 0x02000000 | 0x00200000 | 0x00100000;
        var handle = CreateFileW(@"\\?\" + path, 0x80, 3, 0, 3, flags, 0);
        try
        {
            if (handle.IsInvalid) throw new IOException("无法确认展开目录，请检查位置和权限。", new Win32Exception(Marshal.GetLastPInvokeError()));
            if (GetFileType(handle) != 1) throw new IOException("分段展开需要本机目录。");
            RequireDirectory(File.GetAttributes(handle));
            LocalPath.ValidateSource(path);
            var pinned = handle;
            handle = null!;
            return pinned;
        }
        finally { handle?.Dispose(); }
    }

    internal static void RequireDirectory(FileAttributes attributes)
    {
        if ((attributes & FileAttributes.Directory) == 0 ||
            (attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint | FileAttributes.Device | (FileAttributes)0x00400000)) != 0)
            throw new IOException("分段展开的位置不是本机可用的普通目录，未采用不完整范围。");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);
}
