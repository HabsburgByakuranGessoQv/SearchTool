using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Search.Infrastructure.Files;
using Search.Contracts;

namespace Search.Infrastructure.Indexing;

internal sealed class IndexStorageMissingException : IOException
{
    internal IndexStorageMissingException(Exception inner) : base("尚未创建本机正文索引目录。", inner) { }
}

internal sealed record IndexStorageFileStamp(ulong Volume, ulong FileId, long Bytes, long Modified);

// Index-local pinned directories and no-replacement publication. Pending files,
// receipts and generation payloads remain isolated from caches and result data.
internal sealed class IndexStorageDirectory : IDisposable
{
    internal const int MaximumFiles = 260;
    internal const int MaximumIndexes = 32;
    private readonly List<SafeFileHandle> handles = [];
    internal string Root { get; }

    internal IndexStorageDirectory(string dataDirectory, string indexId, bool create)
        : this(dataDirectory, indexId, create, catalogOnly: false) { }

    private IndexStorageDirectory(string dataDirectory, string indexId, bool create, bool catalogOnly)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("正文索引持久保存需要 Windows 本机磁盘。");
        try
        {
            if (!catalogOnly && !BodyIndexDefinitionContract.Id(indexId)) throw new ArgumentException("索引标识无效。");
            var parent = LocalSourcePathPolicy.Validate(dataDirectory);
            OpenChain(parent);
            // Resolve the already pinned parent to its volume GUID. Later file
            // creation cannot be redirected by a changed drive-letter mapping.
            var catalog = Path.Combine(FinalName(handles[^1], physical: true), "body-indexes");
            if (create) Directory.CreateDirectory(catalog);
            OpenOwnedDirectory(catalog, create);
            Root = catalogOnly ? catalog : Path.Combine(catalog, indexId);
            if (!catalogOnly)
            {
                if (create) Directory.CreateDirectory(Root);
                OpenOwnedDirectory(Root, create);
            }
        }
        catch { Dispose(); throw; }
    }

    internal static string[] ListIndexIds(string dataDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IndexStorageDirectory catalog;
        try { catalog = new(dataDirectory, "", create: false, catalogOnly: true); }
        catch (IndexStorageMissingException) { return []; }
        using (catalog)
        {
            var ids = new List<string>();
            foreach (var path in Directory.EnumerateFileSystemEntries(catalog.Root))
            {
                token.ThrowIfCancellationRequested();
                var id = Path.GetFileName(path);
                if (ids.Count >= MaximumIndexes || !BodyIndexDefinitionContract.Id(id))
                    throw Invalid("本机索引目录包含未确认的项目或超过数量上限，原内容已保留。");
                catalog.OpenDirectory(path);
                ids.Add(id);
            }
            token.ThrowIfCancellationRequested();
            return ids.Order(StringComparer.Ordinal).ToArray();
        }
    }

    private void OpenOwnedDirectory(string path, bool create)
    {
        try { OpenDirectory(path); }
        catch (FileNotFoundException error) when (!create) { throw new IndexStorageMissingException(error); }
        catch (DirectoryNotFoundException error) when (!create) { throw new IndexStorageMissingException(error); }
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

    internal PendingFile Create()
    {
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
                catch (Exception cleanup) { throw new AggregateException("索引临时文件创建及清理均失败，已保留故障。", error, cleanup); }
            }
            finally { handle.Dispose(); }
            throw;
        }
    }

    internal FileStream OpenRead(string name, IndexStorageFileStamp? expected = null)
    {
        ValidateName(name);
        var path = Path.Combine(Root, name);
        var handle = Open(path, 0x80000080, 1, 3, 0x40200000);
        try
        {
            var stamp = Stamp(handle);
            if (!SamePath(FinalName(handle, physical: IsPhysical(path)), path) || stamp.Bytes < (name.EndsWith(".pending", StringComparison.Ordinal) ? 0 : 1) || stamp.Bytes > MaximumLength(name) ||
                expected is not null && expected != stamp) throw Invalid("保存的正文索引已变化或超过容量，请重新选择。");
            return new(handle, FileAccess.Read, 65536, isAsync: true);
        }
        catch { handle.Dispose(); throw; }
    }

    internal FileStream LockPublication(bool create)
    {
        var path = Path.Combine(Root, "index.lock");
        var handle = Open(path, 0xC0000080, 0, create ? 4u : 3u, 0x00200080);
        try
        {
            var stamp = Stamp(handle);
            if (stamp.Bytes != 0 || !SamePath(FinalName(handle, physical: IsPhysical(path)), path)) throw Invalid("正文索引发布锁无法确认。");
            return new(handle, FileAccess.ReadWrite, 1, isAsync: false);
        }
        catch { handle.Dispose(); throw; }
    }

    internal string[] ListNames()
    {
        var names = new List<string>();
        var inspected = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(Root))
        {
            if (++inspected > MaximumFiles + 1) throw Invalid("索引目录超出检查上限，原内容已保留。");
            var name = Path.GetFileName(path);
            if (name == "index.lock") continue;
            ValidateName(name);
            if (names.Count >= MaximumFiles) throw Invalid("索引文件数量超过上限。");
            names.Add(name);
        }
        return names.Order(StringComparer.Ordinal).ToArray();
    }

    internal static IndexStorageFileStamp Stamp(SafeFileHandle handle)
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

        internal void Publish(string root, string name)
        {
            ValidateName(name);
            if (name.EndsWith(".pending", StringComparison.Ordinal)) throw Invalid("暂存文件不是提交目标。");
            if (Published || disposed || !SamePath(Path.GetDirectoryName(initialPath)!, root) ||
                !SamePath(FinalName(handle, physical: true), initialPath)) throw Invalid("临时正文索引身份已变化。");
            var stamp = Stamp(handle);
            if (stamp.Bytes < 1 || stamp.Bytes > MaximumLength(name))
                throw Invalid("正文索引临时文件大小无效。");
            // The pinned parent stays unchanged, and the original file handle
            // performs the rename. Never replace an existing index record.
            Rename(handle, Path.Combine(root, name));
            Published = true;
        }

        internal void Discard()
        {
            if (!Published && !disposed)
            {
                if (!SamePath(FinalName(handle, physical: true), initialPath)) throw Invalid("临时正文索引位置已变化，已保留。");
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

    internal static bool IsReceipt(string name) => name.EndsWith(".commit", StringComparison.Ordinal);
    internal static bool IsGeneration(string name) => name.EndsWith(".generation", StringComparison.Ordinal);
    internal static string Id(string name) { ValidateName(name); return name[..32]; }
    private static int MaximumLength(string name) => IsReceipt(name) ? IndexCommitReceipt.MaximumBytes : IndexGenerationProtection.MaximumBytes;
    private static void ValidateName(string name)
    {
        if (name.Length < 33 || !BodyIndexDefinitionContract.Id(name[..32]) ||
            name[32..] is not (".generation" or ".commit" or ".pending"))
            throw Invalid("索引目录包含未确认的名称，原文件已保留。");
    }
    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);
    private static SafeFileHandle Open(string path, uint access, uint share, uint disposition, uint flags)
    {
        var handle = CreateFileW(NativePath(path), access, share, IntPtr.Zero, disposition, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error(); handle.Dispose();
        if (error == 2) throw new FileNotFoundException("正文索引文件不存在。");
        if (error == 3) throw new DirectoryNotFoundException("正文索引目录不存在。");
        throw new IOException("无法安全打开正文索引保存位置。", new Win32Exception(error));
    }
    private static FileInformation Inspect(SafeFileHandle handle, bool directory)
    {
        if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
            ((info.Attributes & (uint)FileAttributes.Directory) != 0) != directory ||
            !directory && info.Links != 1 || info.Volume == 0 || info.IndexHigh == 0 && info.IndexLow == 0)
            throw Invalid("正文索引保存位置不是可确认的普通本机文件或文件夹。");
        return info;
    }
    private static bool IsPhysical(string path) => path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase);
    private static string NativePath(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;
    private static string FinalName(SafeFileHandle handle, bool physical = false)
    {
        var value = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, value, (uint)value.Capacity, physical ? 1u : 0u);
        if (length == 0 || length >= value.Capacity) throw Invalid("无法确认正文索引保存位置。");
        var path = value.ToString();
        if (physical)
        {
            if (!IsPhysical(path) || path.Length < 49 || path[47] != '}' || path[48] != '\\' ||
                !Guid.TryParseExact(path.Substring(11, 36), "D", out _)) throw Invalid("无法确认本机卷身份。");
            return path;
        }
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.Length < 7 || path[5] != ':')
            throw Invalid("正文索引保存位置不是本机磁盘。");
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
                throw new IOException("正文索引未能发布，已有正文索引不会覆盖。", new Win32Exception(Marshal.GetLastWin32Error()));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    private static void Delete(SafeFileHandle handle)
    {
        byte value = 1;
        if (!SetFileDisposition(handle, 4, ref value, 1))
            throw new IOException("部分临时正文索引文件未能清理，已保留。", new Win32Exception(Marshal.GetLastWin32Error()));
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
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation value);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder name, uint capacity, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, IntPtr value, uint size);
    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileDisposition(SafeFileHandle handle, int kind, ref byte value, uint size);
}
