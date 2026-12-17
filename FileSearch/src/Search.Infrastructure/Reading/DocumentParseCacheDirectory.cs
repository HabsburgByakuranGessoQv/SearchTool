using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Search.Infrastructure.Files;
using Search.Infrastructure.Runtime;

namespace Search.Infrastructure.Reading;

internal sealed record DocumentParseCacheFileStamp(ulong Volume, ulong FileId, long Bytes, long Modified);

// Cache-local Windows handles pin every directory component and physical volume.
// Only protected records belong here. No dependency on saved-session storage,
// result databases, or their cleanup policy. Publication never replaces a file.
internal sealed class DocumentParseCacheDirectory : IDisposable
{
    internal const int MaximumFiles = 64;
    private readonly List<SafeFileHandle> handles = [];
    internal string Root { get; }

    internal DocumentParseCacheDirectory(string dataDirectory, bool create)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("解析缓存持久保存需要 Windows 本机磁盘。");
        try
        {
            var parent = LocalSourcePathPolicy.Validate(dataDirectory);
            OpenChain(parent);
            // Resolve the already pinned parent to its volume GUID. Later file
            // creation cannot be redirected by a changed drive-letter mapping.
            Root = Path.Combine(FinalName(handles[^1], physical: true), "document-parse-cache");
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
        var path = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".pending");
        var handle = Open(path, 0xC0010080, 0, 1, 0x40200080);
        try
        {
            _ = Inspect(handle, directory: false);
            if (!SamePath(FinalName(handle, physical: IsPhysical(path)), path)) throw Invalid("临时文件位置无法确认。");
            return new(handle, path);
        }
        catch (Exception error)
        {
            try
            {
                try { Delete(handle); }
                catch (Exception cleanup) { ReaderFaultPolicy.ThrowReadCleanupFailure(error, cleanup, CancellationToken.None); throw; }
            }
            finally { handle.Dispose(); }
            throw;
        }
    }

    internal FileStream OpenRead(string id, DocumentParseCacheFileStamp? expected = null)
    {
        ValidateId(id);
        var path = Path.Combine(Root, id + ".dpc");
        var handle = Open(path, 0x80000080, 1, 3, 0x40200000);
        try
        {
            var stamp = Stamp(handle);
            if (!SamePath(FinalName(handle, physical: IsPhysical(path)), path) || stamp.Bytes > DocumentParseCacheProtection.MaximumBytes ||
                expected is not null && expected != stamp) throw Invalid("保存的解析缓存已变化或超过容量，请重新选择。");
            return new(handle, FileAccess.Read, 65536, isAsync: true);
        }
        catch { handle.Dispose(); throw; }
    }

    internal FileStream LockPublication()
    {
        var path = Path.Combine(Root, "cache.lock");
        var handle = Open(path, 0xC0000080, 0, 4, 0x00200080);
        try
        {
            var stamp = Stamp(handle);
            if (stamp.Bytes != 0 || !SamePath(FinalName(handle, physical: IsPhysical(path)), path)) throw Invalid("解析缓存发布锁无法确认。");
            return new(handle, FileAccess.ReadWrite, 1, isAsync: false);
        }
        catch { handle.Dispose(); throw; }
    }

    internal string[] ListIds()
    {
        var ids = new List<string>();
        var inspected = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(Root))
        {
            if (++inspected > MaximumFiles + 1) throw Invalid("解析缓存目录超出检查上限，已保留原内容。");
            var name = Path.GetFileName(path);
            if (name == "cache.lock") continue;
            var id = Path.GetFileNameWithoutExtension(path);
            if (name != id + ".dpc" || !IsId(id))
                throw Invalid("解析缓存目录包含未确认的内容，已保留原文件。");
            if (ids.Count >= MaximumFiles) throw Invalid("解析缓存文件数量超过上限。");
            ids.Add(id);
        }
        return ids.Order(StringComparer.Ordinal).ToArray();
    }

    // Recheck the exact identity, then authenticate the held file using this
    // module's protection codec before deleting through the same handle.
    internal bool Remove(string id, DocumentParseCacheFileStamp expected, Func<FileStream, bool> authenticate)
    {
        ValidateId(id);
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(authenticate);
        var path = Path.Combine(Root, id + ".dpc");
        using var handle = Open(path, 0x80010080, 0, 3, 0x00200000);
        var observed = Stamp(handle);
        if (!SamePath(FinalName(handle, physical: true), path) || observed != expected ||
            observed.Bytes is < 1 or > DocumentParseCacheProtection.MaximumBytes)
            throw Invalid("解析缓存文件已变化，未清理。");
        using var input = new FileStream(handle, FileAccess.Read, 65536, isAsync: false);
        // Authentication and deletion share an exclusive handle. Equal length
        // and restored timestamps are not accepted as proof of unchanged bytes.
        if (!authenticate(input) || input.Position != input.Length || Stamp(handle) != expected) return false;
        Delete(handle);
        return true;
    }

    internal static DocumentParseCacheFileStamp Stamp(SafeFileHandle handle)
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
                !SamePath(FinalName(handle, physical: true), initialPath)) throw Invalid("临时解析缓存身份已变化。");
            var stamp = Stamp(handle);
            if (stamp.Bytes is < 1 or > DocumentParseCacheProtection.MaximumBytes)
                throw Invalid("解析缓存临时文件大小无效。");
            // The pinned parent stays unchanged, and the original file handle
            // performs the rename. Never replace an existing cache record.
            Rename(handle, Path.Combine(root, id + ".dpc"));
            Published = true;
        }

        internal void Discard()
        {
            if (!Published && !disposed)
            {
                if (!SamePath(FinalName(handle, physical: true), initialPath)) throw Invalid("临时解析缓存位置已变化，已保留。");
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

    private static bool IsId(string value) => DocumentParseKey.Hash(value);
    internal static void ValidateId(string value)
    { if (!IsId(value)) throw new ArgumentException("解析缓存保存标识无效。", nameof(value)); }
    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);
    private static SafeFileHandle Open(string path, uint access, uint share, uint disposition, uint flags)
    {
        var handle = CreateFileW(NativePath(path), access, share, IntPtr.Zero, disposition, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error(); handle.Dispose();
        if (error == 2) throw new FileNotFoundException("解析缓存文件不存在。");
        if (error == 3) throw new DirectoryNotFoundException("解析缓存目录不存在。");
        throw new IOException("无法安全打开解析缓存保存位置。", new Win32Exception(error));
    }
    private static FileInformation Inspect(SafeFileHandle handle, bool directory)
    {
        if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
            ((info.Attributes & (uint)FileAttributes.Directory) != 0) != directory ||
            !directory && info.Links != 1 || info.Volume == 0 || info.IndexHigh == 0 && info.IndexLow == 0)
            throw Invalid("解析缓存保存位置不是可确认的普通本机文件或文件夹。");
        return info;
    }
    private static bool IsPhysical(string path) => path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase);
    private static string NativePath(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;
    private static string FinalName(SafeFileHandle handle, bool physical = false)
    {
        var value = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, value, (uint)value.Capacity, physical ? 1u : 0u);
        if (length == 0 || length >= value.Capacity) throw Invalid("无法确认解析缓存保存位置。");
        var path = value.ToString();
        if (physical)
        {
            if (!IsPhysical(path) || path.Length < 49 || path[47] != '}' || path[48] != '\\' ||
                !Guid.TryParseExact(path.Substring(11, 36), "D", out _)) throw Invalid("无法确认本机卷身份。");
            return path;
        }
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.Length < 7 || path[5] != ':')
            throw Invalid("解析缓存保存位置不是本机磁盘。");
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
                throw new IOException("解析缓存未能发布，已有解析缓存不会覆盖。", new Win32Exception(Marshal.GetLastWin32Error()));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    private static void Delete(SafeFileHandle handle)
    {
        byte value = 1;
        if (!SetFileDisposition(handle, 4, ref value, 1))
            throw new IOException("部分临时解析缓存文件未能清理，已保留。", new Win32Exception(Marshal.GetLastWin32Error()));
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


