using Microsoft.Win32.SafeHandles;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Reading;

// Holds the exact data-directory ancestry and writer until the recovery reader is closed.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class RecoveryWriterLease : IDisposable
{
    private readonly List<SafeFileHandle> directories = [];
    private SafeFileHandle? pendingDirectory, pendingWriter;
    private FileStream? writer;
    private bool openAttempted, disposeAttempted;

    public FileStream Writer => writer ?? throw new InvalidOperationException("数据锁尚未打开。");

    public void Open(string dataDirectory)
    {
        if (openAttempted || disposeAttempted) throw new InvalidOperationException("数据锁已经使用。");
        openAttempted = true;
        OwnedStaging.OpenRecoveryWriter(dataDirectory, this);
    }

    internal void TrackDirectory(SafeFileHandle handle)
    {
        pendingDirectory = handle;
        directories.Add(handle);
        pendingDirectory = null;
    }

    internal void ReserveDirectories(int count) => directories.EnsureCapacity(count);

    internal void TrackWriter(SafeFileHandle handle) => pendingWriter = handle;

    internal void AdoptWriter()
    {
        var handle = pendingWriter ?? throw new InvalidOperationException("数据锁句柄不存在。");
        writer = new FileStream(handle, FileAccess.ReadWrite, 4096, isAsync: true);
        pendingWriter = null;
    }

    public void Dispose()
    {
        if (disposeAttempted) throw new InvalidOperationException("数据锁的关闭状态尚未确认。");
        disposeAttempted = true;
        writer?.Dispose(); writer = null;
        pendingWriter?.Dispose(); pendingWriter = null;
        pendingDirectory?.Dispose(); pendingDirectory = null;
        while (directories.Count != 0)
        {
            var last = directories.Count - 1;
            directories[last].Dispose();
            directories.RemoveAt(last);
        }
    }
}

internal sealed partial class OwnedStaging
{
    internal static void OpenRecoveryWriter(string dataDirectory, RecoveryWriterLease owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var path = LocalSourcePathPolicy.Validate(dataDirectory);
        var root = Path.GetPathRoot(path) ?? throw new IOException("数据位置不可用。");
        var parts = path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        owner.ReserveDirectories(checked(parts.Length + 1));
        var parent = OpenHandle(root, false, true, 0x00100021);
        owner.TrackDirectory(parent);
        _ = ReadIdentity(parent, true);
        foreach (var part in parts)
        {
            parent = CreateRelative(parent, part, null, 0x001000A1, 0x00200021, 1);
            owner.TrackDirectory(parent);
            _ = ReadIdentity(parent, true);
        }
        SafeFileHandle handle;
        try { handle = CreateRelative(parent, "writer.lock", null, 0xC0100080, 0x00200040, 1, share: 0); }
        catch (RelativeOpenException error) when (error.Status == unchecked((int)0xC0000043))
        { throw new IOException("数据锁正被使用。", unchecked((int)0x80070020)); }
        catch (RelativeOpenException error) when (error.Status is unchecked((int)0xC0000034) or unchecked((int)0xC000003A))
        { throw new FileNotFoundException("数据锁不存在。", error); }
        owner.TrackWriter(handle);
        _ = ReadIdentity(handle, false);
        if (!StringComparer.Ordinal.Equals(Path.GetFileName(FinalPath(handle)), "writer.lock") ||
            ReaderWorkspace.VolumeGuid(handle) != ReaderWorkspace.VolumeGuid(parent))
            throw new IOException("数据锁位置无法确认。");
        owner.AdoptWriter();
    }
}
