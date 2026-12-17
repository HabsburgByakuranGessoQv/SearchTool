using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Search.Contracts;

namespace Search.Worker.Filters;

// Only a pinned private copy reaches this adapter. It owns no path, opens no files,
// and has no write API. Clones share lifetime, not cursor position.
[ComVisible(true), ClassInterface(ClassInterfaceType.None), ComDefaultInterface(typeof(IFilterInputStream))]
public sealed class FilterInputStream : IFilterInputStream, IFilterSequentialStream, IDisposable
{
    private const int InvalidArgument = unchecked((int)0x80070057);
    private const int AccessDenied = unchecked((int)0x80030005);
    private const int InvalidFunction = unchecked((int)0x80030001);
    private const int Reverted = unchecked((int)0x80030102);
    private const int ReadFault = unchecked((int)0x8003001E);
    private readonly State state;
    private long position;
    private readonly bool owner;

    internal FilterInputStream(Stream pinnedSource)
    {
        ArgumentNullException.ThrowIfNull(pinnedSource);
        if (!pinnedSource.CanRead || !pinnedSource.CanSeek || pinnedSource.Length < 0 ||
            pinnedSource.Length > FilterWorkerContract.MaximumSourceBytes)
            throw new ArgumentException("IFilter只读流必须是有界可定位来源。");
        state = new(pinnedSource, pinnedSource.Length); owner = true;
    }
    private FilterInputStream(State state, long position) { this.state = state; this.position = position; }

    public int Read(IntPtr buffer, uint count, IntPtr read)
    {
        lock (state)
        {
            if (read != IntPtr.Zero) Marshal.WriteInt32(read, 0);
            if (state.Closed) return Reverted;
            if (count != 0 && buffer == IntPtr.Zero) return InvalidArgument;
            try
            {
                var available = Math.Max(0, state.Length - position);
                var requested = (long)Math.Min(count, (ulong)available);
                var bytes = new byte[(int)Math.Min(65536, requested)];
                long copied = 0;
                state.Source.Position = Math.Min(position, state.Length);
                while (copied < requested)
                {
                    var taken = state.Source.Read(bytes, 0, (int)Math.Min(bytes.Length, requested - copied));
                    if (taken == 0) return ReadFault; // pinned size must not change
                    Marshal.Copy(bytes, 0, IntPtr.Add(buffer, checked((int)copied)), taken);
                    copied += taken; position += taken;
                    if (read != IntPtr.Zero) Marshal.WriteInt32(read, checked((int)copied));
                }
                return copied == count ? 0 : 1; // S_FALSE is required on a short read
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or NotSupportedException or OverflowException)
            { return ReadFault; }
        }
    }
    public int Write(IntPtr buffer, uint count, IntPtr written)
    {
        if (written != IntPtr.Zero) Marshal.WriteInt32(written, 0);
        return AccessDenied;
    }
    public int Seek(long move, uint origin, IntPtr newPosition)
    {
        lock (state)
        {
            if (state.Closed) return Reverted;
            if (origin > 2) return InvalidArgument;
            try
            {
                var next = checked((origin == 0 ? 0 : origin == 1 ? position : state.Length) + move);
                if (next < 0) return InvalidFunction;
                position = next;
                if (newPosition != IntPtr.Zero) Marshal.WriteInt64(newPosition, position);
                return 0;
            }
            catch (OverflowException) { return InvalidFunction; }
        }
    }
    public int SetSize(ulong size) => AccessDenied;
    // No sink callbacks or outward writes. Unsupported optional IStream methods
    // fail explicitly; the caller must not fall back to IPersistFile.
    public int CopyTo(IFilterInputStream target, ulong count, IntPtr read, IntPtr written)
    {
        if (read != IntPtr.Zero) Marshal.WriteInt64(read, 0);
        if (written != IntPtr.Zero) Marshal.WriteInt64(written, 0);
        return InvalidFunction;
    }
    public int Commit(uint flags) { lock (state) return state.Closed ? Reverted : 0; }
    public int Revert() => InvalidFunction;
    public int LockRegion(ulong offset, ulong length, uint type) => InvalidFunction;
    public int UnlockRegion(ulong offset, ulong length, uint type) => InvalidFunction;
    public int Stat(out STATSTG stat, uint flags)
    {
        lock (state)
        {
            stat = default;
            if (state.Closed) return Reverted;
            if (flags > 2) return InvalidArgument;
            stat.type = 2; stat.cbSize = state.Length; stat.grfMode = 0; // STGTY_STREAM, STGM_READ
            return 0; // no original path/name or timestamps disclosed
        }
    }
    public int Clone(out IFilterInputStream? clone)
    {
        lock (state)
        {
            clone = null;
            if (state.Closed) return Reverted;
            if (state.Clones >= 64) return unchecked((int)0x80030008);
            state.Clones++; clone = new FilterInputStream(state, position); return 0;
        }
    }
    public void Dispose()
    {
        if (owner) lock (state) state.Closed = true;
        // The owner revokes every clone before its externally owned pin is closed.
    }
    private sealed class State(Stream source, long length)
    {
        internal readonly Stream Source = source;
        internal readonly long Length = length;
        internal bool Closed;
        internal int Clones;
    }
}

// Preserve HRESULT, especially S_FALSE at EOF. Using a void-returning managed
// IStream adapter would silently turn a short read into S_OK at the COM boundary.
[ComVisible(true), Guid("0000000C-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IFilterInputStream
{
    [PreserveSig] int Read(IntPtr buffer, uint count, IntPtr read);
    [PreserveSig] int Write(IntPtr buffer, uint count, IntPtr written);
    [PreserveSig] int Seek(long move, uint origin, IntPtr newPosition);
    [PreserveSig] int SetSize(ulong size);
    [PreserveSig] int CopyTo([MarshalAs(UnmanagedType.Interface)] IFilterInputStream target, ulong count, IntPtr read, IntPtr written);
    [PreserveSig] int Commit(uint flags);
    [PreserveSig] int Revert();
    [PreserveSig] int LockRegion(ulong offset, ulong length, uint type);
    [PreserveSig] int UnlockRegion(ulong offset, ulong length, uint type);
    [PreserveSig] int Stat(out STATSTG stat, uint flags);
    [PreserveSig] int Clone([MarshalAs(UnmanagedType.Interface)] out IFilterInputStream? clone);
}

[ComVisible(true), Guid("0C733A30-2A1C-11CE-ADE5-00AA0044773D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IFilterSequentialStream
{
    [PreserveSig] int Read(IntPtr buffer, uint count, IntPtr read);
    [PreserveSig] int Write(IntPtr buffer, uint count, IntPtr written);
}

[ComImport, Guid("00000109-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFilterPersistStream
{
    [PreserveSig] int GetClassID(out Guid classId);
    [PreserveSig] int IsDirty();
    [PreserveSig] int Load([MarshalAs(UnmanagedType.Interface)] IFilterInputStream stream);
    [PreserveSig] int Save([MarshalAs(UnmanagedType.Interface)] IFilterInputStream stream, [MarshalAs(UnmanagedType.Bool)] bool clearDirty);
    [PreserveSig] int GetSizeMax(out ulong size);
}
