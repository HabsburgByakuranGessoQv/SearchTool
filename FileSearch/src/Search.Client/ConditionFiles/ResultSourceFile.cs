using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Search.Client;

namespace Search.Client.ConditionFiles;

// Callers retain their own source identity, size and destination checks.
internal static class ResultSourceFile
{
    internal static FileStream OpenRead(string path, int bufferSize)
    {
        path = LocalPath.ValidateSource(path);
        const uint flags = 0x00100000 | 0x00200000 | 0x40000000 | 0x08000000;
        SafeFileHandle? handle = CreateFile(@"\\?\" + path, 0x80000000, 1, IntPtr.Zero, 3, flags, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                throw error switch
                {
                    2 => new FileNotFoundException("文件已不存在。", path),
                    3 => new DirectoryNotFoundException("所在文件夹已不存在。"),
                    5 => new UnauthorizedAccessException("无法读取文件，请检查访问权限。"),
                    _ => new IOException("无法读取文件，请检查位置和占用情况。", new Win32Exception(error))
                };
            }
            if (GetFileType(handle) != 1) throw new IOException("请选择本机普通文件。");
            ValidateAttributes(File.GetAttributes(handle));
            var source = new FileStream(handle, FileAccess.Read, bufferSize, isAsync: true);
            handle = null;
            return source;
        }
        finally { handle?.Dispose(); }
    }

    internal static void ValidateAttributes(FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.Offline | (FileAttributes)0x00400000)) != 0)
            throw new IOException("文件尚未在本机完整可用，未读取。");
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("请选择本机普通文件。");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);
}
