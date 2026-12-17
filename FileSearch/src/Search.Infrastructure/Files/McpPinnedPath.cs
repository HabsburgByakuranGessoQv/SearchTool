using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Search.Infrastructure.Discovery;

namespace Search.Infrastructure.Files;

// Experimental, not connected to MCP authorization or file actions. This only covers
// existing local directory roots and regular files, and fails closed on ambiguity.
internal sealed class McpPinnedPath : IDisposable, IAsyncDisposable
{
    internal readonly record struct Identity(uint Volume, ulong FileId);
    private readonly List<SafeFileHandle> handles;
    private readonly RootAnchor anchor;
    private readonly SafeFileHandle rootHandle, fileHandle;
    private readonly Identity rootIdentity, fileIdentity;
    private readonly string rootName, fileName;
    private bool disposed;

    private McpPinnedPath(RootAnchor anchor, List<SafeFileHandle> handles, SafeFileHandle rootHandle, SafeFileHandle fileHandle,
        Identity rootIdentity, Identity fileIdentity, string rootName, string fileName)
    { this.anchor = anchor; this.handles = handles; this.rootHandle = rootHandle; this.fileHandle = fileHandle; this.rootIdentity = rootIdentity; this.fileIdentity = fileIdentity; this.rootName = rootName; this.fileName = fileName; }

    internal sealed class RootAnchor : IDisposable
    {
        private readonly object gate = new();
        private readonly SafeFileHandle handle;
        private readonly Identity identity;
        private readonly string name;
        private bool disposed;
        internal RootAnchor(SafeFileHandle handle, Identity identity, string name)
        { this.handle = handle; this.identity = identity; this.name = name; }
        internal McpPinnedPath OpenRead(string file)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (IdentityOf(Inspect(handle, directory: true)) != identity) throw Denied();
                return McpPinnedPath.OpenRead(this, name, identity, file);
            }
        }
        internal DirectoryLease OpenDirectory(string directory)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (IdentityOf(Inspect(handle, directory: true)) != identity) throw Denied();
                return DirectoryLease.Open(this, name, identity, directory);
            }
        }
        internal void VerifyLive()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (IdentityOf(Inspect(handle, directory: true)) != identity) throw Denied();
            }
        }
        public void Dispose() { lock (gate) { if (disposed) return; disposed = true; handle.Dispose(); } }
    }

    // Holds the checked directory and its path components while a caller is deciding
    // whether a historical search root is inside the authorized root. This does not
    // authorize individual results or by itself enable a historical task.
    internal sealed class DirectoryLease : IDisposable
    {
        private readonly RootAnchor anchor;
        private readonly List<SafeFileHandle> handles;
        private readonly SafeFileHandle root, directory;
        private readonly Identity rootIdentity, directoryIdentity;
        private readonly string rootName, directoryName;
        private bool disposed;

        private DirectoryLease(RootAnchor anchor, List<SafeFileHandle> handles, SafeFileHandle root,
            SafeFileHandle directory, Identity rootIdentity, Identity directoryIdentity, string rootName, string directoryName)
        { this.anchor = anchor; this.handles = handles; this.root = root; this.directory = directory;
            this.rootIdentity = rootIdentity; this.directoryIdentity = directoryIdentity; this.rootName = rootName; this.directoryName = directoryName; }

        internal static DirectoryLease Open(RootAnchor anchor, string name, Identity expectedRoot, string target)
        {
            var handles = new List<SafeFileHandle>();
            try
            {
                var root = OpenChain(name, handles, finalFile: false);
                var rootIdentity = IdentityOf(Inspect(root, directory: true));
                if (rootIdentity != expectedRoot) throw Denied();
                var directory = OpenChain(target, handles, finalFile: false);
                var targetIdentity = IdentityOf(Inspect(directory, directory: true));
                if (rootIdentity.Volume != targetIdentity.Volume) throw Denied();
                var rootName = FinalName(root); var directoryName = FinalName(directory);
                var paths = new WindowsPathSemantics();
                try { if (!paths.WithinExclusion(directoryName, rootName)) throw Denied(); }
                catch (Search.Application.InvalidExclusionPathException) { throw Denied(); }
                return new(anchor, handles, root, directory, rootIdentity, targetIdentity, rootName, directoryName);
            }
            catch (Exception error) { McpAcquisitionCleanup.DisposeAll(handles.AsEnumerable().Reverse(), error); throw; }
        }

        internal void Verify()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            anchor.VerifyLive();
            if (IdentityOf(Inspect(root, directory: true)) != rootIdentity ||
                IdentityOf(Inspect(directory, directory: true)) != directoryIdentity ||
                FinalName(root) != rootName || FinalName(directory) != directoryName) throw Denied();
        }

        internal bool Contains(McpPinnedPath file, bool recursive)
        {
            Verify(); file.Verify();
            return ContainsName(file.fileName, file.fileIdentity, recursive);
        }

        internal bool Contains(DirectoryLease child, bool recursive)
        {
            Verify(); child.Verify();
            return ContainsName(child.directoryName, child.directoryIdentity, recursive);
        }

        private bool ContainsName(string name, Identity identity, bool recursive)
        {
            if (directoryIdentity.Volume != identity.Volume) return false;
            var paths = new WindowsPathSemantics();
            try
            {
                if (!paths.WithinExclusion(name, directoryName)) return false;
                if (recursive || paths.Same(name, directoryName)) return true;
                var parent = Path.GetDirectoryName(name);
                return parent is not null && paths.Same(parent, directoryName);
            }
            catch (Search.Application.InvalidExclusionPathException) { throw Denied(); }
        }

        public void Dispose() { if (disposed) return; disposed = true; DisposeAll(handles); }
    }

    internal static RootAnchor OpenRoot(string root)
    {
        var handles = new List<SafeFileHandle>();
        SafeFileHandle? retained = null;
        try
        {
            var handle = OpenChain(root, handles, finalFile: false);
            var info = Inspect(handle, directory: true);
            var identity = IdentityOf(info); var name = FinalName(handle);
            // Keep the original object alive, while allowing the user to rename the directory.
            retained = Open(name, directory: true, share: 7);
            if (IdentityOf(Inspect(retained, directory: true)) != identity || FinalName(retained) != name) throw Denied();
            // Release the temporary chain before transferring the retained root.
            // If that fails, the retained handle must not escape without an owner.
            DisposeAll(handles);
            handles.Clear();
            var anchor = new RootAnchor(retained, identity, name); retained = null; return anchor;
        }
        catch (Exception error)
        {
            var resources = handles.AsEnumerable().Reverse().Cast<IDisposable>();
            if (retained is not null) resources = new IDisposable[] { retained }.Concat(resources);
            McpAcquisitionCleanup.DisposeAll(resources, error);
            throw;
        }
    }

    private static McpPinnedPath OpenRead(RootAnchor anchor, string root, Identity expectedRoot, string file)
    {
        var handles = new List<SafeFileHandle>();
        try
        {
            var rootHandle = OpenChain(root, handles, finalFile: false);
            var rootIdentity = IdentityOf(Inspect(rootHandle, directory: true));
            if (rootIdentity != expectedRoot) throw Denied();
            var fileHandle = OpenChain(file, handles, finalFile: true);
            var info = Inspect(fileHandle, directory: false);
            if (info.NumberOfLinks != 1) throw Denied();
            var fileIdentity = IdentityOf(info);
            if (rootIdentity.Volume != fileIdentity.Volume) throw Denied();
            var rootName = FinalName(rootHandle); var fileName = FinalName(fileHandle);
            var paths = new WindowsPathSemantics();
            try { if (!paths.WithinExclusion(fileName, rootName) || paths.Same(fileName, rootName)) throw Denied(); }
            catch (Search.Application.InvalidExclusionPathException) { throw Denied(); }
            return new(anchor, handles, rootHandle, fileHandle, rootIdentity, fileIdentity, rootName, fileName);
        }
        catch (Exception error) { McpAcquisitionCleanup.DisposeAll(handles.AsEnumerable().Reverse(), error); throw; }
    }

    internal byte[] Read(long offset, int count)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (offset < 0 || count is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(count));
        var result = new byte[count];
        try
        {
            Verify(); var length = RandomAccess.Read(fileHandle, result, offset); Verify();
            if (length == result.Length) return result;
            var trimmed = result[..length]; CryptographicOperations.ZeroMemory(result); return trimmed;
        }
        catch { CryptographicOperations.ZeroMemory(result); throw; }
    }

    internal void Verify()
    {
        anchor.VerifyLive();
        if (IdentityOf(Inspect(rootHandle, directory: true)) != rootIdentity ||
            IdentityOf(Inspect(fileHandle, directory: false)) != fileIdentity || Inspect(fileHandle, directory: false).NumberOfLinks != 1 ||
            FinalName(rootHandle) != rootName || FinalName(fileHandle) != fileName) throw Denied();
    }

    // The caller must own and supervise the original target process handle, keep
    // this lease alive, and confirm that process has exited before releasing it.
    // The returned value is meaningful only inside that target process.
    internal IntPtr DuplicateReadHandleTo(SafeProcessHandle target)
    {
        ArgumentNullException.ThrowIfNull(target);
        ObjectDisposedException.ThrowIf(disposed, this);
        if (target.IsInvalid || target.IsClosed) throw Denied();
        Verify();
        if (!DuplicateHandle(GetCurrentProcess(), fileHandle, target, out var remote, 0x81, false, 0))
            throw new IOException("文件句柄交接失败。", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        return remote;
    }

    internal bool SameFile(McpPinnedPath other)
    {
        Verify(); other.Verify();
        return fileIdentity == other.fileIdentity && StringComparer.Ordinal.Equals(fileName, other.fileName);
    }

    // Open a second read lease while the original remains pinned, then verify that
    // both handles still name the same object. Ownership passes to the caller.
    internal McpPinnedPath OpenVerifiedCopy()
    {
        Verify();
        var copy = anchor.OpenRead(fileName);
        try { if (!SameFile(copy)) throw Denied(); return copy; }
        catch (Exception error) { McpAcquisitionCleanup.DisposeAll([copy], error); throw; }
    }

    // Limited diagnostic only. Synchronous filesystem I/O can block indefinitely;
    // this must not be exposed to production requests without worker supervision.
    internal void VerifySmallSourceHash(string? expectedHash, long expectedSize)
    {
        if (expectedHash is null || expectedHash.Length != 64 || expectedSize is < 0 or > 65536) throw Denied();
        byte[] expected;
        try { expected = Convert.FromHexString(expectedHash); }
        catch (FormatException) { throw Denied(); }
        byte[]? bytes = null;
        try
        {
            Verify();
            if (RandomAccess.GetLength(fileHandle) != expectedSize) throw Denied();
            bytes = expectedSize == 0 ? [] : Read(0, checked((int)expectedSize));
            if (bytes.Length != expectedSize) throw Denied();
            var actual = SHA256.HashData(bytes);
            try { if (!CryptographicOperations.FixedTimeEquals(expected, actual)) throw Denied(); }
            finally { CryptographicOperations.ZeroMemory(actual); }
            Verify();
            if (RandomAccess.GetLength(fileHandle) != expectedSize) throw Denied();
        }
        finally { CryptographicOperations.ZeroMemory(expected); if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    }

    private static SafeFileHandle OpenChain(string path, List<SafeFileHandle> handles, bool finalFile)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Length < 3 || path.IndexOf(':', 2) >= 0) throw Denied();
        var full = LocalSourcePathPolicy.Validate(path);
        if (full.Length > 32760) throw Denied();
        var root = Path.GetPathRoot(full) ?? throw Denied();
        var parts = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 128 || finalFile && parts.Length == 0) throw Denied();
        var current = root;
        var handle = Open(current, directory: true); Track(handle); _ = Inspect(handle, directory: true);
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            var directory = i < parts.Length - 1 || !finalFile;
            handle = Open(current, directory); Track(handle); _ = Inspect(handle, directory);
        }
        return handle;

        void Track(SafeFileHandle opened)
        {
            try { handles.Add(opened); }
            catch (Exception error) { McpAcquisitionCleanup.DisposeAll([opened], error); throw; }
        }
    }

    private static SafeFileHandle Open(string path, bool directory, uint? share = null)
    {
        // Metadata-only handles do not enforce the sharing behavior needed here.
        var handle = CreateFileW(path, 0x81, share ?? (directory ? 3u : 1u), IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var denied = Denied();
            McpAcquisitionCleanup.DisposeAll([handle], denied);
            throw denied;
        }
        return handle;
    }
    private static FileInformation Inspect(SafeFileHandle handle, bool directory)
    {
        if (GetFileType(handle) != 1 || !GetFileInformationByHandleEx(handle, 9, out var tag, Marshal.SizeOf<AttributeTagInfo>()) ||
            (tag.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
            ((tag.Attributes & (uint)FileAttributes.Directory) != 0) != directory ||
            !GetFileInformationByHandle(handle, out var info)) throw Denied();
        return info;
    }
    private static Identity IdentityOf(FileInformation info)
    {
        var id = ((ulong)info.IndexHigh << 32) | info.IndexLow;
        if (info.VolumeSerial == 0 || id == 0) throw Denied();
        return new(info.VolumeSerial, id);
    }
    private static string FinalName(SafeFileHandle handle)
    {
        var text = new StringBuilder(32768);
        var size = GetFinalPathNameByHandleW(handle, text, (uint)text.Capacity, 0);
        if (size == 0 || size >= text.Capacity) throw Denied();
        var name = text.ToString();
        if (!name.StartsWith(@"\\?\", StringComparison.Ordinal) || name.Length < 7 || name[5] != ':') throw Denied();
        return LocalSourcePathPolicy.Validate(name[4..]);
    }
    private static IOException Denied() => new("无法确认所选文件位于已授权的本机位置。");
    private static void DisposeAll(List<SafeFileHandle> handles)
        => McpAcquisitionCleanup.DisposeAll(handles.AsEnumerable().Reverse());
    public void Dispose() { if (disposed) return; disposed = true; DisposeAll(handles); }
    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }

    [StructLayout(LayoutKind.Sequential)] private struct AttributeTagInfo { public uint Attributes; public uint ReparseTag; }
    [StructLayout(LayoutKind.Sequential)] private struct FileInformation
    {
        public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint VolumeSerial, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out AttributeTagInfo information, int size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, SafeFileHandle source, SafeProcessHandle targetProcess,
        out IntPtr target, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
}
