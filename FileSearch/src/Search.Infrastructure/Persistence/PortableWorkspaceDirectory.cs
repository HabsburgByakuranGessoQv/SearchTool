using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Persistence;

// Module-local Windows handles pin every directory component. Pending files
// remain handle-owned until a non-replacing rename; cleanup never uses a path.
internal sealed class PortableWorkspaceDirectory : IDisposable
{
    internal const int MaximumPackages = 512;
    private readonly List<SafeFileHandle> handles = [];
    internal string Root { get; }

    internal PortableWorkspaceDirectory(string dataDirectory, bool create)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("会话持久保存需要 Windows 本机磁盘。");
        try
        {
            var parent = LocalSourcePathPolicy.Validate(dataDirectory);
            OpenChain(parent);
            // Resolve the already pinned parent to its volume GUID. Later file
            // creation cannot be redirected by a changed drive-letter mapping.
            Root = Path.Combine(FinalName(handles[^1], physical: true), "portable-workspaces");
            if (create) Directory.CreateDirectory(Root);
            OpenDirectory(Root);
        }
        catch { Dispose(); throw; }
    }

    private void OpenChain(string path)
    {
        var current = Path.GetPathRoot(path) ?? throw Invalid("数据目录无效。");
        OpenDirectory(current);
        foreach (var component in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        { current = Path.Combine(current, component); OpenDirectory(current); }
    }

    private void OpenDirectory(string path)
    {
        var handle = Open(path, 0x81, 3, 3, 0x02200000);
        try
        {
            var info = Inspect(handle, directory: true);
            if (info.Volume == 0 || !SamePath(FinalName(handle, physical: IsPhysical(path)), path)) throw Invalid("目录映射已变化。");
            handles.Add(handle);
        }
        catch { handle.Dispose(); throw; }
    }

    internal PendingFile Create(string id)
    {
        ValidateId(id);
        var path = Path.Combine(Root, id + ".pending");
        var handle = Open(path, 0xC0010080, 0, 1, 0x40200080);
        try
        {
            _ = Inspect(handle, directory: false);
            if (!SamePath(FinalName(handle, physical: IsPhysical(path)), path)) throw Invalid("临时文件位置无法确认。");
            return new(handle, path);
        }
        catch (Exception error)
        {
            try { Delete(handle); } catch (Exception cleanup) { error.Data["PortableWorkspace.FileCleanup"] = cleanup; }
            handle.Dispose(); throw;
        }
    }

    internal FileStream OpenRead(string id, PortableWorkspaceFileStamp? expected = null)
    {
        ValidateId(id);
        var path = Path.Combine(Root, id + ".fsw");
        var handle = Open(path, 0x80000080, 1, 3, 0x40200000);
        try
        {
            var stamp = Stamp(handle);
            if (!SamePath(FinalName(handle, physical: IsPhysical(path)), path) || stamp.Bytes > PortableWorkspaceContract.MaximumBytes ||
                expected is not null && expected != stamp) throw Invalid("保存的会话已变化或超过容量，请重新选择。");
            return new(handle, FileAccess.Read, 65536, isAsync: true);
        }
        catch { handle.Dispose(); throw; }
    }

    internal FileStream LockPublication()
    {
        var path = Path.Combine(Root, "publication.lock");
        var handle = Open(path, 0xC0000080, 0, 4, 0x00200080);
        try
        {
            var stamp = Stamp(handle);
            if (stamp.Bytes != 0 || !SamePath(FinalName(handle, physical: IsPhysical(path)), path)) throw Invalid("会话发布锁无法确认。");
            return new(handle, FileAccess.ReadWrite, 1, isAsync: false);
        }
        catch { handle.Dispose(); throw; }
    }

    internal string[] ListIds()
    {
        var ids = new List<string>();
        foreach (var path in Directory.EnumerateFiles(Root, "*.fsw", SearchOption.TopDirectoryOnly))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (!IsId(id)) continue;
            if (ids.Count >= MaximumPackages) throw Invalid("已保存会话数量超过 512 个，请先另存整理。");
            ids.Add(id);
        }
        return ids.Order(StringComparer.Ordinal).ToArray();
    }

    internal static PortableWorkspaceFileStamp Stamp(SafeFileHandle handle)
    {
        var value = Inspect(handle, directory: false);
        return new(value.Volume, ((ulong)value.IndexHigh << 32) | value.IndexLow,
            checked((long)(((ulong)value.SizeHigh << 32) | value.SizeLow)),
            ((long)value.Write.dwHighDateTime << 32) | (uint)value.Write.dwLowDateTime);
    }

    internal sealed class PendingFile : IDisposable
    {
        private readonly SafeFileHandle handle;
        private readonly string initialPath;
        private bool disposed;
        internal bool Published { get; private set; }
        internal FileStream Stream { get; }

        internal PendingFile(SafeFileHandle handle, string initialPath)
        {
            this.handle = handle; this.initialPath = initialPath;
            Stream = new(handle, FileAccess.ReadWrite, 65536, isAsync: true);
        }

        internal void Publish(string root, string id)
        {
            ValidateId(id);
            if (Published || disposed || !SamePath(Path.GetDirectoryName(initialPath)!, root) ||
                !SamePath(FinalName(handle, physical: true), initialPath)) throw Invalid("临时会话身份已变化。");
            _ = Stamp(handle);
            // The pinned parent stays unchanged, and the original file handle
            // performs the rename. Never replace an existing saved package.
            Rename(handle, Path.Combine(root, id + ".fsw"));
            Published = true;
        }

        internal void Discard()
        {
            if (!Published && !disposed)
            {
                if (!SamePath(FinalName(handle, physical: true), initialPath)) throw Invalid("临时会话位置已变化，已保留。");
                Delete(handle);
            }
        }
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { Stream.Dispose(); }
            finally { handle.Dispose(); }
        }
    }

    private static bool IsId(string value) => Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty && id.ToString("N") == value;
    internal static void ValidateId(string value)
    { if (!IsId(value)) throw new ArgumentException("会话保存标识无效。", nameof(value)); }
    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);
    private static SafeFileHandle Open(string path, uint access, uint share, uint disposition, uint flags)
    {
        var handle = CreateFileW(NativePath(path), access, share, IntPtr.Zero, disposition, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error(); handle.Dispose();
        throw new IOException("无法安全打开会话保存位置。", new Win32Exception(error));
    }
    private static FileInformation Inspect(SafeFileHandle handle, bool directory)
    {
        if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
            ((info.Attributes & (uint)FileAttributes.Directory) != 0) != directory ||
            !directory && info.Links != 1 || info.Volume == 0 || info.IndexHigh == 0 && info.IndexLow == 0)
            throw Invalid("会话保存位置不是可确认的普通本机文件或文件夹。");
        return info;
    }
    private static bool IsPhysical(string path) => path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase);
    private static string NativePath(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;
    private static string FinalName(SafeFileHandle handle, bool physical = false)
    {
        var value = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, value, (uint)value.Capacity, physical ? 1u : 0u);
        if (length == 0 || length >= value.Capacity) throw Invalid("无法确认会话保存位置。");
        var path = value.ToString();
        if (physical)
        {
            if (!IsPhysical(path) || path.Length < 49 || path[47] != '}' || path[48] != '\\' ||
                !Guid.TryParseExact(path.Substring(11, 36), "D", out _)) throw Invalid("无法确认本机卷身份。");
            return path;
        }
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.Length < 7 || path[5] != ':')
            throw Invalid("会话保存位置不是本机磁盘。");
        return path[4..];
    }
    private static void Rename(SafeFileHandle handle, string path)
    {
        var characters = NativePath(path).ToCharArray();
        var nameOffset = Marshal.OffsetOf<RenameInformation>(nameof(RenameInformation.Name)).ToInt32();
        var byteLength = checked(characters.Length * sizeof(char));
        var size = Math.Max(Marshal.SizeOf<RenameInformation>(), nameOffset + byteLength + 2);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            for (var i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.WriteInt32(buffer, Marshal.OffsetOf<RenameInformation>(nameof(RenameInformation.NameLength)).ToInt32(), byteLength);
            Marshal.Copy(characters, 0, IntPtr.Add(buffer, nameOffset), characters.Length);
            if (!SetFileInformationByHandle(handle, 3, buffer, (uint)size))
                throw new IOException("会话未能发布，已有会话不会覆盖。", new Win32Exception(Marshal.GetLastWin32Error()));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    private static void Delete(SafeFileHandle handle)
    {
        byte value = 1;
        if (!SetFileDisposition(handle, 4, ref value, 1))
            throw new IOException("部分临时会话文件未能清理，已保留。", new Win32Exception(Marshal.GetLastWin32Error()));
    }
    private static IOException Invalid(string message) => new(message);
    public void Dispose()
    {
        for (var index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();
        handles.Clear();
    }

    [StructLayout(LayoutKind.Sequential)] private struct RenameInformation
    { public byte Replace; public IntPtr Root; public uint NameLength; public char Name; }
    [StructLayout(LayoutKind.Sequential)] private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation value);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder name, uint capacity, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, IntPtr value, uint size);
    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileDisposition(SafeFileHandle handle, int kind, ref byte value, uint size);
}

