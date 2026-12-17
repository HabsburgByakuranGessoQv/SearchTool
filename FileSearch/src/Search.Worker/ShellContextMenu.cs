using System.ComponentModel;
using System.Runtime.InteropServices;
using Search.Contracts;

namespace Search.Worker;

/// <summary>One item or a bounded flat local selection. Shell extensions stay in the owned STA helper.</summary>
internal sealed class ShellContextMenu : IDisposable
{
    private const uint FirstCommand = 1, LastCommand = 0x7fff;
    private readonly WindowProcedure procedure;
    private readonly string className = "FileSearch.ShellMenu." + Guid.NewGuid().ToString("N");
    private readonly nint instance = GetModuleHandle(null);
    private object? shellSelection;
    private IContextMenu? context;
    private IContextMenu2? context2;
    private IContextMenu3? context3;
    private nint owner, menu;
    private ushort atom;
    private uint commandCount;
    private Action? opened;
    private Exception? callbackError;

    internal ShellContextMenu(string[] paths)
    {
        procedure = WindowMessage;
        try
        {
            ValidateNativeLayout();
            paths = ShellMenuSelection.Validate(paths);
            var handler = new Guid("3981E225-F559-11D3-8E3A-00C04F6837D5"); // BHID_SFUIObject
            var menuId = typeof(IContextMenu).GUID;
            object value;
            if (paths.Length == 1)
            {
                var itemId = typeof(IShellItem).GUID;
                Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(paths[0], 0, ref itemId, out var item));
                shellSelection = item;
                Marshal.ThrowExceptionForHR(item.BindToHandler(0, ref handler, ref menuId, out value));
            }
            else
            {
                var identifiers = new nint[paths.Length];
                try
                {
                    for (var index = 0; index < paths.Length; index++)
                        Marshal.ThrowExceptionForHR(Program.Native.SHParseDisplayName(paths[index], 0, out identifiers[index], 0, out _));
                    Marshal.ThrowExceptionForHR(SHCreateShellItemArrayFromIDLists((uint)identifiers.Length, identifiers, out var array));
                    shellSelection = array;
                    Marshal.ThrowExceptionForHR(array.BindToHandler(0, ref handler, ref menuId, out value));
                }
                finally { foreach (var identifier in identifiers) if (identifier != 0) Marshal.FreeCoTaskMem(identifier); }
            }
            context = (IContextMenu)value;
            context3 = value as IContextMenu3;
            context2 = value as IContextMenu2;
            var definition = new WindowClass
            {
                Size = (uint)Marshal.SizeOf<WindowClass>(), Procedure = procedure,
                Instance = instance, ClassName = className
            };
            atom = RegisterClassEx(ref definition);
            if (atom == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            owner = CreateWindowEx(0x80, className, "系统文件操作", 0x80000000, 0, 0, 1, 1, 0, 0, instance, 0);
            if (owner == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            menu = CreatePopupMenu();
            if (menu == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            var queried = context.QueryContextMenu(menu, 0, FirstCommand, LastCommand, 0);
            Marshal.ThrowExceptionForHR(queried);
            commandCount = (uint)queried & 0xffff;
            if (commandCount is 0 or > LastCommand) throw new IOException("此文件没有可用的系统菜单项目。");
        }
        catch { Dispose(); throw; }
    }

    /// <summary>Returns after dismissal/dispatch, not completion of the selected external action.</summary>
    internal void Show(Action onOpened, int? x = null, int? y = null)
    {
        ArgumentNullException.ThrowIfNull(onOpened);
        ObjectDisposedException.ThrowIf(owner == 0, this);
        ValidatePosition(x, y);
        opened = onOpened;
        Point point;
        if (x is { } screenX && y is { } screenY) point = new Point { X = screenX, Y = screenY };
        else if (!GetCursorPos(out point)) throw new Win32Exception(Marshal.GetLastWin32Error());
        ShowWindow(owner, 4); // Do not steal activation before the explicit foreground request.
        SetForegroundWindow(owner);
        uint selected;
        try
        {
            var alignment = GetSystemMetrics(40) != 0 ? 0x8u : 0u; // SM_MENUDROPALIGNMENT / TPM_RIGHTALIGN
            selected = TrackPopupMenuEx(menu, 0x100 | 0x2 | alignment, point.X, point.Y, owner, 0);
            PostMessage(owner, 0, 0, 0);
        }
        finally { ShowWindow(owner, 0); opened = null; }
        if (callbackError is { } error) throw new IOException("系统菜单未能响应。", error);
        if (selected == 0) return; // Dismissal or failure: never claim an operation succeeded.
        var offset = CommandOffset(selected, commandCount);
        var command = new InvokeInfo
        {
            Size = Marshal.SizeOf<InvokeInfo>(), Mask = 0x4000 | 0x20000000, // UNICODE | PTINVOKE
            Window = owner, Verb = (nint)offset, VerbW = (nint)offset,
            Show = 1, Point = point
        };
        Marshal.ThrowExceptionForHR(context!.InvokeCommand(ref command));
        GetWindowThreadProcessId(GetClipboardOwner(), out var clipboardProcess);
        // Preserve formats the Shell provides through delayed rendering after this Worker exits.
        if (clipboardProcess == Environment.ProcessId) Marshal.ThrowExceptionForHR(OleFlushClipboard());
    }

    private nint WindowMessage(nint window, uint message, nuint wParam, nint lParam)
    {
        try
        {
            if (message == 0x117 && opened is { } notify)
            {
                opened = null; notify(); // Menu message loop entered; the client startup deadline may stop.
            }
            if (message is 0x117 or 0x2b or 0x2c or 0x120)
            {
                if (context3 is not null && context3.HandleMenuMsg2(message, wParam, lParam, out var result) >= 0)
                    return result;
                if (message != 0x120 && context2 is not null && context2.HandleMenuMsg(message, wParam, lParam) >= 0)
                    return 0;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            callbackError ??= error;
            EndMenu(); // No managed exception may cross the unmanaged window-procedure boundary.
        }
        return DefWindowProc(window, message, wParam, lParam);
    }

    public void Dispose()
    {
        // Keep this owner alive until the caller finishes pumping Shell-owned dialogs.
        if (menu != 0) { DestroyMenu(menu); menu = 0; }
        if (owner != 0) { DestroyWindow(owner); owner = 0; }
        if (atom != 0) { UnregisterClass(className, instance); atom = 0; }
        context2 = null; context3 = null; // All context interfaces share one RCW, released exactly once.
        if (context is not null) { Marshal.ReleaseComObject(context); context = null; }
        if (shellSelection is not null) { Marshal.ReleaseComObject(shellSelection); shellSelection = null; }
        GC.KeepAlive(procedure);
    }

    internal static void ReportUnconfirmed() => MessageBox(0,
        "系统菜单操作未确认完成，请先检查文件或已打开的窗口，不要重复执行。", "系统文件操作", 0x10);

    internal static void ValidatePosition(int? x, int? y)
    {
        if (x.HasValue != y.HasValue || x is < -1000000 or > 1000000 || y is < -1000000 or > 1000000)
            throw new ArgumentException("系统菜单位置无效。");
    }

    internal static uint CommandOffset(uint selected, uint count)
    {
        if (count is 0 or > LastCommand || selected < FirstCommand || selected - FirstCommand >= count)
            throw new InvalidDataException("系统菜单返回了无效命令。");
        return selected - FirstCommand;
    }

    internal static void ValidateNativeLayout()
    {
        if (Marshal.SizeOf<InvokeInfo>() != (IntPtr.Size == 8 ? 104 : 64) ||
            Marshal.SizeOf<WindowClass>() != (IntPtr.Size == 8 ? 80 : 48))
            throw new InvalidOperationException("系统菜单结构与当前进程位宽不一致。");
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint context, ref Guid handler, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object result);
        [PreserveSig] int GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(uint kind, out nint name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
    }
    // Repeat the complete vtable for each IID; do not rely on managed interface inheritance.
    // Only the first IShellItemArray method is used; later slots are deliberately not exposed.
    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(nint context, ref Guid handler, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object result);
    }
    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeInfo info);
        [PreserveSig] int GetCommandString(nuint command, uint flags, nint reserved, nint text, uint maximum);
    }
    [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeInfo info);
        [PreserveSig] int GetCommandString(nuint command, uint flags, nint reserved, nint text, uint maximum);
        [PreserveSig] int HandleMenuMsg(uint message, nuint wParam, nint lParam);
    }
    [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeInfo info);
        [PreserveSig] int GetCommandString(nuint command, uint flags, nint reserved, nint text, uint maximum);
        [PreserveSig] int HandleMenuMsg(uint message, nuint wParam, nint lParam);
        [PreserveSig] int HandleMenuMsg2(uint message, nuint wParam, nint lParam, out nint result);
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct InvokeInfo
    {
        public int Size; public uint Mask; public nint Window, Verb, Parameters, Directory;
        public int Show; public uint HotKey; public nint Icon, Title, VerbW, ParametersW, DirectoryW, TitleW; public Point Point;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint WindowProcedure(nint window, uint message, nuint wParam, nint lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WindowClass
    {
        public uint Size, Style; public WindowProcedure Procedure; public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? MenuName; public string ClassName; public nint SmallIcon;
    }
    [DllImport("ole32.dll")] private static extern int OleFlushClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateItemFromParsingName(string path, nint context, ref Guid iid, out IShellItem item);
    [DllImport("shell32.dll")] private static extern int SHCreateShellItemArrayFromIDLists(uint count,
        [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] nint[] identifiers, out IShellItemArray array);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WindowClass definition);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowEx(uint extended, string className, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string name, nint instance);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint owner, nint parameters);
    [DllImport("user32.dll")] private static extern bool EndMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int MessageBox(nint owner, string text, string title, uint type);
}

