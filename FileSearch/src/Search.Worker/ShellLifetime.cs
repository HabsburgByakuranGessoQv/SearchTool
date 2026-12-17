using System.Runtime.InteropServices;

namespace Search.Worker;

/// <summary>Free-threaded IUnknown lets Shell-owned threads retain this host while their UI exists.</summary>
internal sealed class ShellLifetime : IDisposable
{
    private static readonly List<ShellLifetime> RetainedUntilProcessExit = [];
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryInterfaceDelegate(IntPtr self, ref Guid id, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ReferenceDelegate(IntPtr self);
    private readonly QueryInterfaceDelegate query;
    private readonly ReferenceDelegate add, release;
    private readonly IntPtr table, instance;
    private int references = 1;
    private bool ownerReleased;
    public int References => Volatile.Read(ref references);
    public ShellLifetime()
    {
        query = QueryInterface; add = _ => (uint)Interlocked.Increment(ref references); release = _ => (uint)Interlocked.Decrement(ref references);
        table = Marshal.AllocHGlobal(IntPtr.Size * 3); instance = Marshal.AllocHGlobal(IntPtr.Size);
        Marshal.WriteIntPtr(table, 0, Marshal.GetFunctionPointerForDelegate(query));
        Marshal.WriteIntPtr(table, IntPtr.Size, Marshal.GetFunctionPointerForDelegate(add));
        Marshal.WriteIntPtr(table, IntPtr.Size * 2, Marshal.GetFunctionPointerForDelegate(release));
        Marshal.WriteIntPtr(instance, table); SHSetInstanceExplorer(instance);
    }
    private int QueryInterface(IntPtr self, ref Guid id, out IntPtr result)
    {
        if (id == new Guid("00000000-0000-0000-C000-000000000046")) { result = instance; add(instance); return 0; }
        result = IntPtr.Zero; return unchecked((int)0x80004002);
    }
    public void ReleaseOwner() { if (ownerReleased) return; ownerReleased = true; release(instance); }
    public void Dispose()
    {
        SHSetInstanceExplorer(IntPtr.Zero);
        // On an invocation error, COM can still own references: let process exit reclaim the allocation.
        if (References > (ownerReleased ? 0 : 1)) { RetainedUntilProcessExit.Add(this); return; }
        Marshal.FreeHGlobal(instance); Marshal.FreeHGlobal(table);
        GC.KeepAlive(query); GC.KeepAlive(add); GC.KeepAlive(release);
    }
    [DllImport("shell32.dll")] private static extern void SHSetInstanceExplorer(IntPtr reference);
}
