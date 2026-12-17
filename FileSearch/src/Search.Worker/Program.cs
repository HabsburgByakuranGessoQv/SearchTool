using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.Worker;

internal static class Program
{
    private static readonly object OutputGate = new();
    private static bool replied;
    private sealed class MissingApplicationException : IOException;
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 4 && args[0] == "reparse-read")
            return Search.Infrastructure.Discovery.ReparseWorkerEntry.Run(args[1..]);
        if (args.SequenceEqual(new[] { "ifilter" })) return Filters.FilterWorkerCommand.Run();
        if (!OperatingSystem.IsWindows() || !args.SequenceEqual(new[] { "shell" })) return 2;
        RpcRequest? request = null;
        var oleInitialized = false;
        var apartment = Thread.CurrentThread.GetApartmentState().ToString();
        Marshal.ThrowExceptionForHR(Native.CoInitializeEx(IntPtr.Zero, 2 | 4));
        try
        {
            request = Frames.ReadAsync<RpcRequest>(Console.OpenStandardInput(), CancellationToken.None).GetAwaiter().GetResult();
            if (request.ProtocolVersion != Protocol.Version || request.RequestId.Length != 32 || !request.RequestId.All(Uri.IsHexDigit))
                throw new InvalidDataException("系统操作协议不一致。");
            if (request.Command is not ("open" or "reveal" or "revealSelection" or "properties" or "applications" or "openProgram" or "openAssociated" or "openEditor" or "contextMenu")) throw new ArgumentException("不支持这项系统操作。");
            var path = LocalSourcePathPolicy.Validate(ValidatePath(request.Payload.GetProperty("path").GetString()!));
            string? program = null;
            if (request.Command is "openProgram" or "openAssociated" or "openEditor")
            {
                program = LocalSourcePathPolicy.Validate(ValidatePath(request.Payload.GetProperty("program").GetString()!));
                if (!string.Equals(Path.GetExtension(program), ".exe", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("请选择本机的应用程序（.exe）。");
                if (!File.Exists(program)) throw new MissingApplicationException();
            }
            var revealFolder = false;
            var unavailableItems = 0;
            string[]? revealPaths = null;
            if (request.Command == "reveal") (path, revealFolder) = ResolveRevealTarget(path);
            else if (request.Command == "revealSelection")
            {
                revealPaths = ShellRevealSelection.Validate(request.Payload.GetProperty("paths").Deserialize<string[]>(Protocol.Json)
                    ?? throw new ArgumentException("定位列表为空。"));
                if (!StringComparer.Ordinal.Equals(path, revealPaths[0])) throw new ArgumentException("定位目标不一致。");
                foreach (var selectedPath in revealPaths) LocalSourcePathPolicy.Validate(selectedPath);
                var parent = LocalSourcePathPolicy.Validate(Path.GetDirectoryName(path)!);
                if (!Directory.Exists(parent)) throw new FileNotFoundException("文件所在文件夹已移动或删除。");
                var existing = revealPaths.Where(selectedPath => File.Exists(selectedPath) || Directory.Exists(selectedPath)).ToArray();
                unavailableItems = revealPaths.Length - existing.Length;
                revealPaths = existing;
                if (revealPaths.Length == 0) { path = parent; revealFolder = true; }
            }
            else if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException("文件已移动或删除。");
            if ((request.Command is "applications" or "openProgram" or "openAssociated" or "openEditor") && Directory.Exists(path)) throw new ArgumentException("请先选择一个文件。");
            ShellOpenPolicy.Validate(request.Command, path, Directory.Exists(path));
            int? menuX = null, menuY = null;
            string[]? menuPaths = null;
            if (request.Command == "contextMenu")
            {
                menuPaths = ShellMenuSelection.Validate(request.Payload.TryGetProperty("paths", out var selection)
                    ? selection.Deserialize<string[]>(Protocol.Json) ?? throw new ArgumentException("系统菜单选择为空。") : [path]);
                if (!StringComparer.Ordinal.Equals(path, menuPaths[0])) throw new ArgumentException("系统菜单目标不一致。");
                foreach (var selectedPath in menuPaths)
                {
                    LocalSourcePathPolicy.Validate(selectedPath);
                    var directory = Directory.Exists(selectedPath);
                    if (!directory && !File.Exists(selectedPath)) throw new FileNotFoundException("所选项目已移动或删除。");
                    ShellOpenPolicy.Validate("open", selectedPath, directory);
                }
                if (request.Payload.TryGetProperty("menuPosition", out var position) && position.ValueKind != JsonValueKind.Null)
                {
                    menuX = position.GetProperty("x").GetInt32(); menuY = position.GetProperty("y").GetInt32();
                    ShellContextMenu.ValidatePosition(menuX, menuY);
                }
            }
            string[]? editorArguments = null;
            if (request.Command == "openEditor")
            {
                var template = request.Payload.GetProperty("template").Deserialize<string[]>(Protocol.Json) ?? throw new ArgumentException("请检查编辑器的打开参数。");
                var lineElement = request.Payload.GetProperty("line");
                var line = lineElement.ValueKind == JsonValueKind.Null ? (long?)null : lineElement.GetInt64();
                editorArguments = ExternalEditorArguments.Build(template, path, line);
            }
            var ownerGone = false;
            _ = Task.Run(() =>
            {
                try { if (Console.OpenStandardInput().ReadByte() == -1) Volatile.Write(ref ownerGone, true); }
                catch (IOException) { Volatile.Write(ref ownerGone, true); }
            });
            using var ownerWatch = new Timer(_ => { if (Volatile.Read(ref ownerGone)) Environment.Exit(0); }, null, 100, 100);
            if (menuPaths is not null)
            {
                Marshal.ThrowExceptionForHR(Native.OleInitialize(IntPtr.Zero));
                oleInitialized = true;
            }
            using var lifetime = new ShellLifetime();
            using var contextMenu = menuPaths is not null ? new ShellContextMenu(menuPaths) : null;
            void Success(string state) => Reply(new(request.RequestId, true, request.Command == "revealSelection"
                ? JsonSerializer.SerializeToElement(new { helperProcessId = Environment.ProcessId, apartment, state, unavailableItems }, Protocol.Json)
                : Result(apartment, state)));
            using var windowObserver = request.Command is "properties" or "openAssociated" ? new Timer(_ =>
            {
                if (Native.HasVisibleWindows()) Success("window");
            }, null, 20, 50) : null;
            if (contextMenu is not null) contextMenu.Show(() => Success("window"), menuX, menuY);
            else if (request.Command == "applications")
            {
                var applications = ShellApplications.Read(path);
                Reply(new(request.RequestId, true, JsonSerializer.SerializeToElement(new { helperProcessId = Environment.ProcessId, apartment, state = "dispatched", applications }, Protocol.Json)));
            }
            else if (request.Command == "openAssociated") ShellApplications.Open(path, program!);
            else if (request.Command is "openProgram" or "openEditor")
            {
                var start = new System.Diagnostics.ProcessStartInfo(program!) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(program!)! };
                if (editorArguments is null) start.ArgumentList.Add(path);
                else foreach (var argument in editorArguments) start.ArgumentList.Add(argument);
                using var launched = System.Diagnostics.Process.Start(start) ?? throw new IOException("无法启动所选应用程序。");
            }
            else if (request.Command == "revealSelection" && !revealFolder)
                RevealSelection(revealPaths!);
            else if (request.Command == "reveal" && !revealFolder)
            {
                Marshal.ThrowExceptionForHR(Native.SHParseDisplayName(path, IntPtr.Zero, out var item, 0, out _));
                try { Marshal.ThrowExceptionForHR(Native.SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0)); }
                finally { Marshal.FreeCoTaskMem(item); }
            }
            else
            {
                var info = new Native.ShellExecuteInfo
                {
                    Size = Marshal.SizeOf<Native.ShellExecuteInfo>(), Mask = 0x100 | 0x400 | (request.Command == "properties" ? 0x0Cu : 0u),
                    Verb = request.Command == "properties" ? "properties" : "open", File = path, Show = 1
                };
                if (!Native.ShellExecuteEx(ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            Success("dispatched");
            lifetime.ReleaseOwner();
            while (lifetime.References > 0 || Native.HasVisibleWindows()) Native.Pump();
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (request?.Command == "contextMenu" && replied) ShellContextMenu.ReportUnconfirmed();
            if (error is Win32Exception { NativeErrorCode: 1223 } && request?.Command == "properties")
            {
                Reply(new(request.RequestId, true, Result(apartment, "cancelled")));
                return 0;
            }
            var message = error switch
            {
                ArgumentException => error.Message,
                MissingApplicationException => "所选应用程序不存在或无法访问，请重新选择。",
                ShellApplications.AssociationChangedException => "所选关联程序已变化，请重新选择打开方式。",
                FileNotFoundException => "文件已移动或删除。",
                InvalidDataException or EndOfStreamException or JsonException or KeyNotFoundException => "系统操作消息不完整或格式不正确。",
                Win32Exception => "Windows无法完成该操作，请检查文件关联或权限。",
                _ => "系统操作未完成，可以重试。"
            };
            Reply(new(request?.RequestId ?? "", false, JsonSerializer.SerializeToElement(new { apartment }, Protocol.Json), "ShellFailed", message));
            return 1;
        }
        finally
        {
            if (oleInitialized) Native.OleUninitialize();
            Native.CoUninitialize();
        }
    }
    private static JsonElement Result(string apartment, string state) => JsonSerializer.SerializeToElement(new { helperProcessId = Environment.ProcessId, apartment, state }, Protocol.Json);
    internal static (string Path, bool OpenFolder) ResolveRevealTarget(string path)
    {
        if (File.Exists(path) || Directory.Exists(path)) return (path, false);
        var parent = Path.GetDirectoryName(path);
        if (parent is null || !Directory.Exists(parent)) throw new FileNotFoundException("文件所在文件夹已移动或删除。");
        return (LocalSourcePathPolicy.Validate(parent), true);
    }
    private static void RevealSelection(string[] paths)
    {
        var parentPath = Path.GetDirectoryName(paths[0]) ?? throw new ArgumentException("无法确认所在文件夹。");
        IntPtr folder = IntPtr.Zero, array = IntPtr.Zero;
        var identifiers = new IntPtr[paths.Length];
        try
        {
            Marshal.ThrowExceptionForHR(Native.SHParseDisplayName(parentPath, IntPtr.Zero, out folder, 0, out _));
            array = Marshal.AllocCoTaskMem(checked(paths.Length * IntPtr.Size));
            for (var index = 0; index < paths.Length; index++)
            {
                Marshal.ThrowExceptionForHR(Native.SHParseDisplayName(paths[index], IntPtr.Zero, out identifiers[index], 0, out _));
                var itemParent = Native.ILCloneFull(identifiers[index]);
                if (itemParent == IntPtr.Zero) throw new IOException("无法确认项目所在文件夹。");
                try
                {
                    if (!Native.ILRemoveLastID(itemParent) || !Native.ILIsEqual(itemParent, folder))
                        throw new IOException("项目所在文件夹已变化，请重新选择。");
                }
                finally { Native.ILFree(itemParent); }
                var child = Native.ILFindLastID(identifiers[index]);
                if (child == IntPtr.Zero) throw new IOException("无法确认所选项目。");
                Marshal.WriteIntPtr(array, index * IntPtr.Size, child);
            }
            Marshal.ThrowExceptionForHR(Native.SHOpenFolderAndSelectItems(folder, (uint)paths.Length, array, 0));
        }
        finally
        {
            if (array != IntPtr.Zero) Marshal.FreeCoTaskMem(array);
            foreach (var item in identifiers) if (item != IntPtr.Zero) Marshal.FreeCoTaskMem(item);
            if (folder != IntPtr.Zero) Marshal.FreeCoTaskMem(folder);
        }
    }
    // Validate again at the process boundary; never accept URI verbs or an executable argument string.
    private static string ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Length > 32760 || path.Contains('\0') || !Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal) ||
            path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':'))
            throw new ArgumentException("请选择本机的完整文件或文件夹路径。");
        return Path.GetFullPath(path);
    }
    private static void Reply(RpcResponse response)
    {
        lock (OutputGate)
        {
            if (replied) return;
            replied = true;
            Frames.WriteAsync(Console.OpenStandardOutput(), response, CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    internal static class Native
    {
        internal delegate bool EnumWindowsCallback(IntPtr window, IntPtr data);
        internal static bool HasVisibleWindows()
        {
            var found = false;
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out var process);
                if (process == Environment.ProcessId && IsWindowVisible(window)) { found = true; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }
        internal static void Pump()
        {
            while (PeekMessage(out var message, IntPtr.Zero, 0, 0, 1)) { TranslateMessage(ref message); DispatchMessage(ref message); }
            MsgWaitForMultipleObjectsEx(0, IntPtr.Zero, 100, 0x4ff, 4);
        }
        [StructLayout(LayoutKind.Sequential)] internal struct Message { public IntPtr Window; public uint Id; public nuint WParam; public nint LParam; public uint Time; public int X, Y; public uint Private; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct ShellExecuteInfo
        {
            public int Size; public uint Mask; public IntPtr Window; public string? Verb, File, Parameters, Directory;
            public int Show; public IntPtr Instance, IdList, Class, ClassKey; public uint HotKey; public IntPtr Icon, Process;
        }
        [DllImport("ole32.dll")] internal static extern int CoInitializeEx(IntPtr reserved, uint flags);
        [DllImport("ole32.dll")] internal static extern void CoUninitialize();
        [DllImport("ole32.dll")] internal static extern int OleInitialize(IntPtr reserved);
        [DllImport("ole32.dll")] internal static extern void OleUninitialize();
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern bool ShellExecuteEx(ref ShellExecuteInfo info);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] internal static extern int SHParseDisplayName(string path, IntPtr context, out IntPtr item, uint attributes, out uint actual);
        [DllImport("shell32.dll")] internal static extern int SHOpenFolderAndSelectItems(IntPtr item, uint count, IntPtr selection, uint flags);
        [DllImport("shell32.dll")] internal static extern IntPtr ILCloneFull(IntPtr item);
        [DllImport("shell32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool ILRemoveLastID(IntPtr item);
        [DllImport("shell32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool ILIsEqual(IntPtr first, IntPtr second);
        [DllImport("shell32.dll")] internal static extern IntPtr ILFindLastID(IntPtr item);
        [DllImport("shell32.dll")] internal static extern void ILFree(IntPtr item);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr data);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool PeekMessage(out Message message, IntPtr window, uint first, uint last, uint remove);
        [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DispatchMessage(ref Message message);
        [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr handles, uint milliseconds, uint mask, uint flags);
    }
}
