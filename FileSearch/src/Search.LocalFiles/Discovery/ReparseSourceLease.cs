using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Search.Infrastructure.Discovery;

/// <summary>Experimental no-follow acquisition. A lease alone never approves a link target.</summary>
internal sealed partial class ReparseSourceLease : IDisposable
{
    private readonly object gate = new();
    private readonly List<SafeFileHandle> handles;
    private readonly ReparseHandleSnapshot? snapshot;
    private readonly ReparseFileIdentity[] directories;
    private readonly string device;
    private readonly ReparseFileIdentity? fileIdentity;
    internal long? FileLength { get; }
    private bool disposed;
    internal ReparseFileIdentity Identity => snapshot?.Identity ?? fileIdentity ?? directories[^1];
    internal ReparseTargetDescriptor Target => snapshot?.Target ?? throw new InvalidOperationException("此租约不是链接。");
    internal string Source { get; }

    private ReparseSourceLease(List<SafeFileHandle> handles, ReparseHandleSnapshot? snapshot,
        ReparseFileIdentity[] directories, string device, string source, ReparseFileIdentity? fileIdentity, long? fileLength)
    { this.handles = handles; this.snapshot = snapshot; this.directories = directories; this.device = device; Source = source;
        this.fileIdentity = fileIdentity; FileLength = fileLength; }

    internal static ReparseSourceLease Acquire(string source, CancellationToken token) => AcquireCore(source, true, token);
    internal static ReparseSourceLease AcquireDirectory(string source, CancellationToken token) => AcquireCore(source, false, token);
    internal static ReparseSourceLease AcquireFile(string source, CancellationToken token) => AcquireCore(source, false, token, true);

    private static ReparseSourceLease AcquireCore(string source, bool link, CancellationToken token, bool file = false)
    {
        var parts = ReparseSourceSpelling.Components(source, allowRoot: !link && !file);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var mappings = new char[32768];
        var count = QueryDosDeviceW(source[..2], mappings, (uint)mappings.Length);
        if (count == 0 || count > mappings.Length) throw Failure();
        var end = Array.IndexOf(mappings, '\0', 0, checked((int)count));
        if (end <= 0) throw Failure();
        var device = ReparseSourceSpelling.PhysicalDevice(new string(mappings, 0, end));
        // Do not reopen the drive letter after lookup: a changed DOS mapping cannot redirect this chain.
        var path = @"\\?\GLOBALROOT" + device + "\\";
        var handles = new List<SafeFileHandle>();
        var identities = new List<ReparseFileIdentity>();
        ReparseHandleSnapshot? snapshot = null;
        ReparseFileIdentity? fileIdentity = null;
        long? fileLength = null;
        try
        {
            var root = Open(path); Track(root);
            var rootIdentity = InspectDirectory(root, device);
            identities.Add(rootIdentity);
            for (var index = 0; index < parts.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                path += (index == 0 ? "" : "\\") + parts[index];
                var current = Open(path); Track(current);
                if ((!link && !file) || index < parts.Length - 1)
                {
                    var identity = InspectDirectory(current, device);
                    if (identity.Volume != rootIdentity.Volume) throw Failure();
                    identities.Add(identity);
                }
                else if (file)
                {
                    fileIdentity = InspectOrdinary(current, device, false);
                    if (fileIdentity.Value.Volume != rootIdentity.Volume) throw Failure();
                    fileLength = RandomAccess.GetLength(current);
                }
                else
                {
                    CheckDevice(current, device);
                    snapshot = ReparseHandleSnapshot.Capture(current);
                    if (snapshot.Identity.Volume != rootIdentity.Volume) throw Failure();
                }
            }
            token.ThrowIfCancellationRequested();
            if (link && snapshot is null) throw Failure();
            return new(handles, snapshot, identities.ToArray(), device, source, fileIdentity, fileLength);
        }
        catch
        {
            snapshot?.Dispose();
            for (var index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();
            throw;
        }

        void Track(SafeFileHandle handle)
        {
            try { handles.Add(handle); }
            catch { handle.Dispose(); throw; }
        }
    }

    internal void Verify()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            for (var index = 0; index < directories.Length; index++)
                if (InspectDirectory(handles[index], device) != directories[index]) throw Failure();
            snapshot?.Verify();
            if (fileIdentity is { } identity && (InspectOrdinary(handles[^1], device, false) != identity ||
                RandomAccess.GetLength(handles[^1]) != FileLength)) throw Failure();
        }
    }

    internal bool ContainsDirectoryIdentity(ReparseFileIdentity identity)
    {
        lock (gate)
        {
            Verify();
            return directories.Contains(identity);
        }
    }

    private static SafeFileHandle Open(string path)
    {
        // FILE_READ_DATA/LIST_DIRECTORY + READ_ATTRIBUTES, FILE_SHARE_READ only.
        // Do not downgrade on sharing violations or use metadata-only handles.
        var handle = CreateFileW(path, 0x81, 1, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        handle.Dispose(); throw Failure();
    }

    private static ReparseFileIdentity InspectDirectory(SafeFileHandle handle, string device)
        => InspectOrdinary(handle, device, true);

    private static ReparseFileIdentity InspectOrdinary(SafeFileHandle handle, string device, bool directory)
    {
        if (GetFileType(handle) != 1 ||
            !GetFileInformationByHandleEx(handle, 9, out AttributeTag tag, Marshal.SizeOf<AttributeTag>()) ||
            (tag.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
            ((tag.Attributes & (uint)FileAttributes.Directory) != 0) != directory ||
            !GetFileInformationByHandleEx(handle, 18, out FileIdentity id, Marshal.SizeOf<FileIdentity>())) throw Failure();
        var identity = new ReparseFileIdentity(id.Volume, id.Low, id.High);
        if (!identity.Valid) throw Failure();
        CheckDevice(handle, device);
        return identity;
    }

    internal byte[] ReadFile(long offset, int count, CancellationToken token)
    {
        if (offset < 0 || count is < 1 or > 65536) throw new ArgumentOutOfRangeException();
        lock (gate)
        {
            token.ThrowIfCancellationRequested(); Verify();
            if (fileIdentity is null || FileLength is not { } length) throw new InvalidOperationException("此租约不是普通文件。");
            if (offset > length) throw new ArgumentOutOfRangeException(nameof(offset));
            var result = new byte[(int)Math.Min(count, length - offset)];
            try
            {
                var total = 0;
                while (total < result.Length)
                {
                    token.ThrowIfCancellationRequested();
                    var read = RandomAccess.Read(handles[^1], result.AsSpan(total), offset + total);
                    if (read == 0) throw Failure();
                    total += read;
                }
                token.ThrowIfCancellationRequested(); Verify();
                return result;
            }
            catch { Array.Clear(result); throw; }
        }
    }

    private static void CheckDevice(SafeFileHandle handle, string device)
    {
        var name = new StringBuilder(32768);
        var size = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, 2); // VOLUME_NAME_NT
        if (size == 0 || size >= name.Capacity ||
            !name.ToString().StartsWith(device + "\\", StringComparison.Ordinal)) throw Failure();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            snapshot?.Dispose();
            for (var index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();
        }
    }

    private static IOException Failure() => new("无法独立固定本机链接来源，未跟随目标。");
}
