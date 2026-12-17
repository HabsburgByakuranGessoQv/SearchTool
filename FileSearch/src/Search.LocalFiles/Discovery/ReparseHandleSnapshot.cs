using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Search.Infrastructure.Discovery;

internal readonly record struct ReparseFileIdentity(ulong Volume, ulong Low, ulong High)
{
    internal bool Valid => Volume != 0 && (Low != 0 || High != 0);
}

/// <summary>Observes an already-open link handle. Does not open a path or authorize its target.</summary>
internal sealed class ReparseHandleSnapshot : IDisposable
{
    private readonly object gate = new();
    private readonly SafeFileHandle handle;
    private readonly byte[] digest;
    private bool disposed;
    internal ReparseFileIdentity Identity { get; }
    internal ReparseTargetDescriptor Target { get; }

    private ReparseHandleSnapshot(SafeFileHandle handle, ReparseFileIdentity identity,
        ReparseTargetDescriptor target, byte[] digest)
    { this.handle = handle; Identity = identity; Target = target; this.digest = digest; }

    // Caller must acquire a no-follow handle and pin ordinary ancestors before calling.
    // Duplicating a handle retains its existing access/sharing; it adds no write exclusion.
    internal static ReparseHandleSnapshot Capture(SafeFileHandle source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!DuplicateHandle(GetCurrentProcess(), source, GetCurrentProcess(), out var owned, 0, false, 2))
        { owned?.Dispose(); throw Failure(); }
        try
        {
            var observation = Observe(owned);
            var result = new ReparseHandleSnapshot(owned, observation.Identity, observation.Target, observation.Digest);
            result.Verify();
            return result;
        }
        catch { owned.Dispose(); throw; }
    }

    internal void Verify()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var current = Observe(handle);
            if (current.Identity != Identity || current.Target != Target ||
                !CryptographicOperations.FixedTimeEquals(current.Digest, digest)) throw Failure();
        }
    }

    private static (ReparseFileIdentity Identity, ReparseTargetDescriptor Target, byte[] Digest) Observe(SafeFileHandle handle)
    {
        var before = Inspect(handle);
        var bytes = new byte[16384];
        if (!DeviceIoControl(handle, 0x000900A8, IntPtr.Zero, 0, bytes, (uint)bytes.Length, out var returned, IntPtr.Zero) ||
            returned > bytes.Length || returned < 8) throw Failure();
        var range = bytes.AsSpan(0, checked((int)returned));
        var target = ReparseTargetDescriptor.Decode(range);
        var after = Inspect(handle);
        if (before != after || (target.Junction ? 0xA0000003u : 0xA000000Cu) != after.Tag) throw Failure();
        return (after.Identity, target, SHA256.HashData(range));
    }

    private static (ReparseFileIdentity Identity, uint Tag) Inspect(SafeFileHandle handle)
    {
        if (handle.IsInvalid || GetFileType(handle) != 1 ||
            !GetFileInformationByHandleEx(handle, 9, out AttributeTag tag, Marshal.SizeOf<AttributeTag>()) ||
            (tag.Attributes & (uint)FileAttributes.ReparsePoint) == 0 ||
            tag.Tag is not (0xA0000003u or 0xA000000Cu) ||
            !GetFileInformationByHandleEx(handle, 18, out FileIdentity id, Marshal.SizeOf<FileIdentity>())) throw Failure();
        var identity = new ReparseFileIdentity(id.Volume, id.Low, id.High);
        if (!identity.Valid) throw Failure();
        return (identity, tag.Tag);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            handle.Dispose();
        }
    }

    private static IOException Failure() => new("无法固定链接本体身份或链接已改变，未跟随目标。");
    [StructLayout(LayoutKind.Sequential)] private struct AttributeTag { public uint Attributes, Tag; }
    [StructLayout(LayoutKind.Sequential)] private struct FileIdentity { public ulong Volume, Low, High; }
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, SafeFileHandle source, IntPtr targetProcess,
        out SafeFileHandle target, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out AttributeTag value, int size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileIdentity value, int size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, uint inputLength,
        [Out] byte[] output, uint outputLength, out uint returned, IntPtr overlapped);
}
