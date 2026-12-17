using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Search.Client.ConditionFiles;

internal sealed record ResultFileContentInfo(long Length, string Sha256, DateTimeOffset? Created,
    DateTimeOffset? Accessed, DateTimeOffset? Modified, FileAttributes? Attributes);

// Keep the original handle through writing, publication and failure cleanup.
internal sealed class OwnedTemporaryFile(SafeFileHandle file) : IDisposable
{
    internal static OwnedTemporaryFile Create(string path)
    {
        var handle = CreateFileW(@"\\?\" + path, 0x40010080, 0, IntPtr.Zero, 1, 0x40000080, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error(); handle.Dispose();
            throw new IOException("无法创建临时文件。", new Win32Exception(error));
        }
        return new OwnedTemporaryFile(handle);
    }

    internal FileStream OpenWrite()
    {
        var process = GetCurrentProcess();
        if (!DuplicateHandle(process, file, process, out var duplicate, 0, false, 2))
            throw new IOException("无法写入临时文件。", new Win32Exception(Marshal.GetLastWin32Error()));
        try { return new FileStream(duplicate, FileAccess.Write, 81920, isAsync: true); }
        catch { duplicate.Dispose(); throw; }
    }

    internal FileStream OpenRead()
    {
        var process = GetCurrentProcess();
        if (!DuplicateHandle(process, file, process, out var duplicate, 0, false, 2))
            throw new IOException("无法读取临时文件。", new Win32Exception(Marshal.GetLastWin32Error()));
        try { return new FileStream(duplicate, FileAccess.Read, 65536, isAsync: false); }
        catch { duplicate.Dispose(); throw; }
    }

    internal SaveTargetStamp Observe() => SaveTargetApproval.ObserveHandle(file);
    internal bool HasSingleLink() => SaveTargetApproval.HasSingleLink(file);
    internal FileAttributes Attributes() => (FileAttributes)ReadBasic().Attributes;
    internal void MakeReadOnly() => SetReadOnly(true);
    internal void MakeWritable() => SetReadOnly(false);

    private FileBasicInformation ReadBasic()
    {
        if (!GetFileInformationByHandleEx(file, 0, out var basic, (uint)Marshal.SizeOf<FileBasicInformation>()))
            throw new IOException("无法确认临时文件属性。", new Win32Exception(Marshal.GetLastWin32Error()));
        return basic;
    }

    private void SetReadOnly(bool readOnly)
    {
        var basic = ReadBasic();
        if (readOnly) basic.Attributes |= (uint)FileAttributes.ReadOnly;
        else basic.Attributes &= ~(uint)FileAttributes.ReadOnly;
        if (!SetFileBasicInformation(file, 0, ref basic, (uint)Marshal.SizeOf<FileBasicInformation>()))
            throw new IOException("无法设置临时文件属性。", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    internal void SetCopyMetadata(ResultFileContentInfo metadata)
    {
        var basic = ReadBasic();
        if (metadata.Created is { } created) basic.CreationTime = created.UtcDateTime.ToFileTimeUtc();
        if (metadata.Accessed is { } accessed) basic.LastAccessTime = accessed.UtcDateTime.ToFileTimeUtc();
        if (metadata.Modified is { } modified) basic.LastWriteTime = modified.UtcDateTime.ToFileTimeUtc();
        if (metadata.Attributes is { } attributes)
        {
            basic.Attributes = (uint)(attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive));
            if (basic.Attributes == 0) basic.Attributes = (uint)FileAttributes.Normal;
        }
        if (!SetFileBasicInformation(file, 0, ref basic, (uint)Marshal.SizeOf<FileBasicInformation>()))
            throw new IOException("无法保留副本的普通属性或时间。", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    internal void Rename(string path, bool replace)
    {
        var characters = (@"\\?\" + path).ToCharArray();
        var byteLength = checked(characters.Length * sizeof(char));
        var nameOffset = Marshal.OffsetOf<RenameInformation>(nameof(RenameInformation.Name)).ToInt32();
        var size = Math.Max(Marshal.SizeOf<RenameInformation>(), checked(nameOffset + byteLength + 2));
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            for (var i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.WriteByte(buffer, 0, replace ? (byte)1 : (byte)0);
            Marshal.WriteInt32(buffer, Marshal.OffsetOf<RenameInformation>(nameof(RenameInformation.NameLength)).ToInt32(), byteLength);
            Marshal.Copy(characters, 0, IntPtr.Add(buffer, nameOffset), characters.Length);
            if (!SetFileInformationByHandle(file, 3, buffer, (uint)size))
                throw new IOException("无法完成文件保存。", new Win32Exception(Marshal.GetLastWin32Error()));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal void Delete()
    {
        byte delete = 1;
        if (!SetFileDisposition(file, 4, ref delete, 1))
            throw new IOException("无法清理临时文件。", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    public void Dispose() => file.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct RenameInformation { public byte Replace; public IntPtr Root; public uint NameLength; public char Name; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInformation { public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime; public uint Attributes; }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out FileBasicInformation information, uint size);
    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileBasicInformation(SafeFileHandle file, int kind, ref FileBasicInformation information, uint size);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, SafeFileHandle source, IntPtr targetProcess,
        out SafeFileHandle target, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, IntPtr information, uint size);
    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileDisposition(SafeFileHandle file, int kind, ref byte information, uint size);
}
