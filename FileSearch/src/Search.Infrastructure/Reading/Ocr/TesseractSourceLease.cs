using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Reading.Ocr;

// Module-local, read-only source admission. Components are opened relative to
// held directory handles, never by re-resolving a checked full source pathname.
internal sealed class TesseractSourceLease : IDisposable
{
    private readonly List<SafeFileHandle> directories = [];
    private readonly Dictionary<string, Entry> files = new(StringComparer.Ordinal);
    private bool disposed;
    private sealed record Entry(FileStream Stream, FileInformation Identity);

    internal static TesseractSourceLease Open(string source, TesseractDeployment deployment, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        source = LocalSourcePathPolicy.Validate(source);
        var root = Path.GetPathRoot(source) ?? throw new IOException("OCR来源缺少本机卷。");
        var components = source[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (components.Length is < 1 or > 256) throw new IOException("OCR来源必须是有界的本机目录，不接受卷根。");
        var lease = new TesseractSourceLease();
        try
        {
            var parent = CreateFileW(root, 0x81, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            lease.directories.Add(parent);
            if (parent.IsInvalid) throw NativeError();
            var rootIdentity = Inspect(parent, true);
            var native = new StringBuilder(32768);
            var length = GetFinalPathNameByHandleW(parent, native, (uint)native.Capacity, 2);
            if (length == 0 || length >= native.Capacity || !native.ToString().StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
                throw new IOException("OCR资产只接受已确认的本机磁盘卷。");
            foreach (var component in components)
            {
                token.ThrowIfCancellationRequested();
                parent = OpenRelative(parent, component, true); lease.directories.Add(parent);
                if (Inspect(parent, true).Volume != rootIdentity.Volume) throw new IOException("OCR来源跨卷，未采用。");
            }
            var parents = new Dictionary<string, SafeFileHandle>(StringComparer.Ordinal) { [""] = parent };
            foreach (var asset in deployment.Assets)
            {
                token.ThrowIfCancellationRequested();
                var parts = asset.Name.Split('/'); var relative = ""; var current = parent;
                for (var i = 0; i < parts.Length - 1; i++)
                {
                    relative = relative.Length == 0 ? parts[i] : relative + "/" + parts[i];
                    if (!parents.TryGetValue(relative, out var directory))
                    {
                        directory = OpenRelative(current, parts[i], true); lease.directories.Add(directory);
                        if (Inspect(directory, true).Volume != rootIdentity.Volume) throw new IOException("OCR模型来源跨卷。");
                        parents.Add(relative, directory);
                    }
                    current = directory;
                }
                SafeFileHandle? handle = OpenRelative(current, parts[^1], false);
                try
                {
                    var identity = Inspect(handle, false);
                    if (identity.Volume != rootIdentity.Volume || Size(identity) != asset.Bytes) throw new IOException("OCR资产长度或卷身份不匹配。");
                    var stream = new FileStream(handle, FileAccess.Read, 65536, isAsync: true); handle = null;
                    try { lease.files.Add(asset.Name, new(stream, identity)); }
                    catch { stream.Dispose(); throw; }
                }
                finally { handle?.Dispose(); }
            }
            return lease;
        }
        catch (Exception error)
        {
            try { lease.Dispose(); } catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
            throw;
        }
    }

    internal FileStream Read(string name)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var entry = files[name]; var current = Inspect(entry.Stream.SafeFileHandle, false);
        if (current.Volume != entry.Identity.Volume || current.IndexHigh != entry.Identity.IndexHigh || current.IndexLow != entry.Identity.IndexLow ||
            Size(current) != Size(entry.Identity)) throw new IOException("OCR来源句柄身份或大小变化。");
        entry.Stream.Position = 0; return entry.Stream;
    }
    private static long Size(FileInformation information) => checked((long)(((ulong)information.SizeHigh << 32) | information.SizeLow));
    private static FileInformation Inspect(SafeFileHandle handle, bool directory)
    {
        if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info)) throw NativeError();
        if ((info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Device)) != 0 ||
            ((info.Attributes & (uint)FileAttributes.Directory) != 0) != directory || info.Volume == 0 ||
            (info.IndexHigh | info.IndexLow) == 0 || !directory && info.Links != 1)
            throw new IOException("OCR来源含链接、非普通文件或无法确认的身份。");
        return info;
    }
    private static SafeFileHandle OpenRelative(SafeFileHandle parent, string name, bool directory)
    {
        if (name.Length is < 1 or > 255 || name is "." or ".." || name.IndexOfAny(['/', '\\', ':', '\0']) >= 0)
            throw new IOException("OCR来源路径分量无效。");
        var text = Marshal.StringToHGlobalUni(name); var unicode = IntPtr.Zero;
        try
        {
            unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            Marshal.StructureToPtr(new UnicodeString { Length = checked((ushort)(name.Length * 2)),
                MaximumLength = checked((ushort)((name.Length + 1) * 2)), Buffer = text }, unicode, false);
            var attributes = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(), RootDirectory = parent.DangerousGetHandle(),
                ObjectName = unicode, Attributes = 0x40 };
            // Existing only, no reparse following, no write/delete sharing. File
            // handles are asynchronous; directories use synchronous traversal.
            var status = NtCreateFile(out var raw, directory ? 0x00100081u : 0x80000000u, ref attributes, out _, IntPtr.Zero, 0,
                1, 1, directory ? 0x00200021u : 0x00200040u, IntPtr.Zero, 0);
            if (status != 0) throw new IOException($"OCR来源相对打开失败：0x{unchecked((uint)status):X8}。");
            return new SafeFileHandle(raw, true);
        }
        finally { if (unicode != IntPtr.Zero) Marshal.FreeHGlobal(unicode); Marshal.FreeHGlobal(text); }
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        List<Exception>? failures = null;
        foreach (var item in files.Values.Reverse()) try { item.Stream.Dispose(); } catch (Exception error) { (failures ??= []).Add(error); }
        foreach (var item in directories.AsEnumerable().Reverse()) try { item.Dispose(); } catch (Exception error) { (failures ??= []).Add(error); }
        if (failures is not null) throw new AggregateException("OCR来源句柄释放未全部确认。", failures);
    }
    private static IOException NativeError() => new("无法安全打开或检查OCR本机来源。", new Win32Exception(Marshal.GetLastWin32Error()));
    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes { public int Length; public IntPtr RootDirectory, ObjectName; public uint Attributes; public IntPtr SecurityDescriptor, SecurityQos; }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatusBlock { public IntPtr Status, Information; }
    [StructLayout(LayoutKind.Sequential)] private struct FileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("ntdll.dll")] private static extern int NtCreateFile(out IntPtr handle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock status, IntPtr size, uint fileAttributes, uint share, uint disposition, uint options, IntPtr ea, uint eaSize);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path,
        uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle handle, StringBuilder path, uint length, uint flags);
}
