using System.Runtime.InteropServices;

namespace Search.Client;

// The recall-on-open bit is meaningful only in a directory enumeration result.
internal static class LocalSourceEntryAttributes
{
    internal static FileAttributes Read(string path)
    {
        if (path.Length == 3) return File.GetAttributes(path);
        if (Path.GetFileName(path).IndexOfAny(['*', '?']) >= 0)
            throw new ArgumentException("请选择具体的文件或文件夹。", nameof(path));
        var handle = FindFirstFileW(@"\\?\" + path, out var data);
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
}
