using System.Runtime.InteropServices;
using System.Text.Json;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.Worker;

/// <summary>Reads installed association metadata only; never opens Windows' online recommendation UI.</summary>
internal static class ShellApplications
{
    internal sealed record Application(string Executable, string Name);
    internal sealed class AssociationChangedException : IOException;

    internal static Application[] Read(string path)
    {
        var extension = Path.GetExtension(path);
        if (extension.Length == 0) return [];
        Marshal.ThrowExceptionForHR(SHAssocEnumHandlers(extension, 0, out var enumerator));
        var results = new List<Application>();
        var responseBytes = 4096;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (var examined = 0; examined < 256 && results.Count < 128; examined++)
            {
                var hr = enumerator.Next(1, out var handler, out var fetched);
                Marshal.ThrowExceptionForHR(hr);
                if (fetched == 0 || handler is null) break;
                try
                {
                    if (handler.GetName(out var executable) < 0) continue;
                    if (!Path.IsPathFullyQualified(executable) || !string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    try { executable = LocalSourcePathPolicy.Validate(executable); }
                    catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { continue; }
                    if (!File.Exists(executable) || !seen.Add(executable)) continue;
                    if (handler.GetUIName(out var name) < 0 || string.IsNullOrWhiteSpace(name) || name.Length > 512) continue;
                    var application = new Application(executable, name);
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(application, Protocol.Json).Length + 1;
                    if (responseBytes + bytes > Protocol.MaxFrameBytes) continue;
                    results.Add(application); responseBytes += bytes;
                }
                finally { Marshal.ReleaseComObject(handler); }
            }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
        return results.OrderBy(value => value.Name, StringComparer.CurrentCulture).ToArray();
    }

    internal static void Open(string path, string executable)
    {
        var extension = Path.GetExtension(path);
        if (extension.Length == 0) throw new ArgumentException("此文件没有关联程序，请选择本机应用程序。");
        Marshal.ThrowExceptionForHR(SHAssocEnumHandlers(extension, 0, out var enumerator));
        try
        {
            for (var examined = 0; examined < 256; examined++)
            {
                var hr = enumerator.Next(1, out var handler, out var fetched);
                Marshal.ThrowExceptionForHR(hr);
                if (fetched == 0 || handler is null) break;
                try
                {
                    if (handler.GetName(out var candidate) < 0 || !Path.IsPathFullyQualified(candidate)) continue;
                    if (!string.Equals(Path.GetFullPath(candidate), executable, StringComparison.Ordinal)) continue;
                    // Revalidate immediately before creating a Shell data object; association metadata may have changed.
                    LocalSourcePathPolicy.Validate(candidate); LocalSourcePathPolicy.Validate(path);
                    Marshal.ThrowExceptionForHR(Program.Native.SHParseDisplayName(path, IntPtr.Zero, out var item, 0, out _));
                    try
                    {
                        var folderId = typeof(IShellFolder).GUID;
                        Marshal.ThrowExceptionForHR(SHBindToParent(item, ref folderId, out var folder, out var child));
                        try
                        {
                            var dataId = new Guid("0000010E-0000-0000-C000-000000000046");
                            Marshal.ThrowExceptionForHR(folder.GetUIObjectOf(IntPtr.Zero, 1, [child], ref dataId, IntPtr.Zero, out var data));
                            if (data == IntPtr.Zero) throw new InvalidDataException("无法取得所选文件。");
                            try { Marshal.ThrowExceptionForHR(handler.Invoke(data)); }
                            finally { Marshal.Release(data); }
                        }
                        finally { Marshal.ReleaseComObject(folder); }
                    }
                    finally { Marshal.FreeCoTaskMem(item); }
                    return;
                }
                finally { Marshal.ReleaseComObject(handler); }
            }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
        throw new AssociationChangedException();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHAssocEnumHandlers(string extension, uint filter, out IEnumAssocHandlers handlers);
    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(IntPtr item, ref Guid id, out IShellFolder folder, out IntPtr child);

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr owner, IntPtr context, IntPtr name, IntPtr eaten, IntPtr item, IntPtr attributes);
        [PreserveSig] int EnumObjects(IntPtr owner, uint flags, out IntPtr objects);
        [PreserveSig] int BindToObject(IntPtr item, IntPtr context, ref Guid id, out IntPtr value);
        [PreserveSig] int BindToStorage(IntPtr item, IntPtr context, ref Guid id, out IntPtr value);
        [PreserveSig] int CompareIDs(nint flags, IntPtr first, IntPtr second);
        [PreserveSig] int CreateViewObject(IntPtr owner, ref Guid id, out IntPtr value);
        [PreserveSig] int GetAttributesOf(uint count, IntPtr items, ref uint attributes);
        [PreserveSig] int GetUIObjectOf(IntPtr owner, uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] items, ref Guid id, IntPtr reserved, out IntPtr value);
        [PreserveSig] int GetDisplayNameOf(IntPtr item, uint flags, IntPtr name);
        [PreserveSig] int SetNameOf(IntPtr owner, IntPtr item, IntPtr name, uint flags, out IntPtr renamed);
    }

    [ComImport, Guid("973810AE-9599-4B88-9E4D-6EE98C9552DA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumAssocHandlers
    {
        [PreserveSig] int Next(uint count, out IAssocHandler handler, out uint fetched);
    }

    [ComImport, Guid("F04061AC-1659-4A3F-A954-775AA57FC083"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAssocHandler
    {
        [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int GetUIName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] out string path, out int index);
        [PreserveSig] int IsRecommended();
        [PreserveSig] int MakeDefault([MarshalAs(UnmanagedType.LPWStr)] string description);
        [PreserveSig] int Invoke(IntPtr data);
        [PreserveSig] int CreateInvoker(IntPtr data, out IntPtr invoker);
    }
}
