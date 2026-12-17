using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32.SafeHandles;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    private static FileStream OpenLocalSource(string path)
    {
        // Request no recall on open and inspect the opened object before reading bytes.
        const uint flags = 0x00100000 | 0x00200000 | 0x40000000 | 0x08000000;
        var nativePath = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;
        SafeFileHandle? handle = CreateSourceFile(nativePath, 0x80000000, 1, IntPtr.Zero, 3, flags, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                throw error switch
                {
                    2 => new FileNotFoundException("文件已不存在。", path),
                    3 => new DirectoryNotFoundException("所在位置已不存在。"),
                    5 => new UnauthorizedAccessException("无法读取文件，请检查访问权限。"),
                    _ => new IOException("无法读取文件，请检查文件位置和占用情况。", new Win32Exception(error))
                };
            }
            if (GetSourceFileType(handle) != 1 || !GetSourceFileInformation(handle, out var information))
                throw new IOException("无法确认文件状态，本次未读取。");
            var attributes = (FileAttributes)information.Attributes;
            LocalSourcePathPolicy.RequireLocalContent(attributes);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new IOException("请选择本机普通文件，本次未读取。");
            var stream = new FileStream(handle, FileAccess.Read, 65536, isAsync: true);
            handle = null;
            return stream;
        }
        finally { handle?.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SourceFileInformation
    {
        public uint Attributes;
        public FILETIME CreationTime, AccessTime, WriteTime;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateSourceFile(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", EntryPoint = "GetFileType", SetLastError = true)]
    private static extern uint GetSourceFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSourceFileInformation(SafeFileHandle handle, out SourceFileInformation information);
}
