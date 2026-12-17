using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Search.Infrastructure.Persistence;

// The original handle owns the temporary file until publication or cleanup.
internal sealed class PathMemoPendingFile : IDisposable
{
    private readonly SafeFileHandle handle;
    private bool published;
    internal FileStream Stream { get; }

    internal PathMemoPendingFile(string path)
    {
        handle = CreateFileW(@"\\?\" + path, 0x40010080, 0, IntPtr.Zero, 1, 0x00200080, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error(); handle.Dispose();
            throw new IOException("无法创建路径缓存临时文件。", new Win32Exception(error));
        }
        try { Stream = new FileStream(handle, FileAccess.Write, 128 * 1024, isAsync: false); }
        catch
        {
            try { byte delete = 1; _ = SetFileDisposition(handle, 4, ref delete, 1); }
            finally { handle.Dispose(); }
            throw;
        }
    }

    internal void Publish(string destination)
    {
        var characters = (@"\\?\" + destination).ToCharArray();
        var offset = Marshal.OffsetOf<RenameInformation>(nameof(RenameInformation.Name)).ToInt32();
        var bytes = checked(characters.Length * sizeof(char));
        var size = Math.Max(Marshal.SizeOf<RenameInformation>(), checked(offset + bytes + 2));
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            for (var i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.WriteByte(buffer, 0, 1);
            Marshal.WriteInt32(buffer, Marshal.OffsetOf<RenameInformation>(nameof(RenameInformation.NameLength)).ToInt32(), bytes);
            Marshal.Copy(characters, 0, IntPtr.Add(buffer, offset), characters.Length);
            if (!SetFileInformationByHandle(handle, 3, buffer, (uint)size))
                throw new IOException("路径缓存未能发布。", new Win32Exception(Marshal.GetLastWin32Error()));
            published = true;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose()
    {
        try
        {
            if (!published)
            {
                byte delete = 1;
                if (!SetFileDisposition(handle, 4, ref delete, 1))
                    throw new IOException("路径缓存临时文件未能清理。", new Win32Exception(Marshal.GetLastWin32Error()));
            }
        }
        finally { Stream.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct RenameInformation
    {
        public byte Replace;
        public IntPtr Root;
        public int NameLength;
        public char Name;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, IntPtr information, uint size);
    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    private static extern bool SetFileDisposition(SafeFileHandle file, int informationClass, ref byte information, uint size);
}
