using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Search.Application;

namespace Search.Infrastructure.Discovery;

internal sealed partial class ReparseSourceLease
{
    internal LinkedContentMetadata CaptureFileMetadata()
    {
        lock (gate)
        {
            Verify();
            if (fileIdentity is null || FileLength is not { } size) throw new IOException("租约不是普通文件。");
            if (!GetBasicInformation(handles[^1], 0, out var basic, Marshal.SizeOf<BasicInformation>())) throw Failure();
            var result = new LinkedContentMetadata(size, DateTimeOffset.FromFileTime(basic.Write).ToUniversalTime(),
                DateTimeOffset.FromFileTime(basic.Created).ToUniversalTime(), DateTimeOffset.FromFileTime(basic.Accessed).ToUniversalTime(),
                (FileAttributes)basic.Attributes);
            result.Validate(); Verify(); return result;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation { public long Created, Accessed, Write, Changed; public uint Attributes; }
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasicInformation(SafeFileHandle handle, int kind, out BasicInformation value, int size);
}
