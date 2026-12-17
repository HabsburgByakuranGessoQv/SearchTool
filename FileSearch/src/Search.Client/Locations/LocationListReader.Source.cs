using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Search.Client;

public static partial class LocationListReader
{
    private static FileStream OpenSource(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        // Open the final entry itself and ask the provider not to recall offline content.
        const uint flags = 0x00100000 | 0x00200000 | 0x40000000 | 0x08000000;
        var handle = CreateFileW(@"\\?\" + path, 0x80000000, 1, 0, 3, flags, 0);
        try
        {
            if (handle.IsInvalid) throw new IOException("清单文件无法读取，请检查位置和权限。", new Win32Exception(Marshal.GetLastPInvokeError()));
            if (GetFileType(handle) != 1) throw new IOException("清单必须是本机普通文件。");
            RequireSourceAttributes(File.GetAttributes(handle));
            LocalPath.ValidateSource(path);
            var stream = new FileStream(handle, FileAccess.Read, 65536, isAsync: true);
            handle = null!;
            return stream;
        }
        finally { handle?.Dispose(); }
    }

    internal static void RequireSourceAttributes(FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device |
            FileAttributes.Offline | (FileAttributes)0x00400000)) != 0)
            throw new IOException("清单不是本机可读取的普通文件，请重新选择。");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);
}
