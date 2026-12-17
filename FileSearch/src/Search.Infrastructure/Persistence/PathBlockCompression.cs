using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Search.Infrastructure.Persistence;

// The Windows Compression API accepts independent XPRESS buffers.
internal sealed class PathBlockCompression : IDisposable
{
    private readonly IntPtr handle;
    private readonly bool encode;

    internal PathBlockCompression(bool encode)
    {
        this.encode = encode;
        const uint xpress = 3;
        if (!(encode ? CreateCompressor(xpress, IntPtr.Zero, out handle) : CreateDecompressor(xpress, IntPtr.Zero, out handle)))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    internal int Transform(ReadOnlySpan<byte> input, Span<byte> output)
    {
        ref byte source = ref MemoryMarshal.GetReference(input);
        ref byte destination = ref MemoryMarshal.GetReference(output);
        nuint size;
        if (!(encode ? Compress(handle, ref source, (nuint)input.Length, ref destination, (nuint)output.Length, out size)
            : Decompress(handle, ref source, (nuint)input.Length, ref destination, (nuint)output.Length, out size)))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return checked((int)size);
    }

    public void Dispose()
    {
        if (encode) CloseCompressor(handle); else CloseDecompressor(handle);
    }

    [DllImport("cabinet.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateCompressor(uint algorithm, IntPtr allocation, out IntPtr handle);
    [DllImport("cabinet.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDecompressor(uint algorithm, IntPtr allocation, out IntPtr handle);
    [DllImport("cabinet.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Compress(IntPtr handle, ref byte source, nuint sourceSize, ref byte output, nuint outputSize, out nuint size);
    [DllImport("cabinet.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Decompress(IntPtr handle, ref byte source, nuint sourceSize, ref byte output, nuint outputSize, out nuint size);
    [DllImport("cabinet.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseCompressor(IntPtr handle);
    [DllImport("cabinet.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDecompressor(IntPtr handle);
}
