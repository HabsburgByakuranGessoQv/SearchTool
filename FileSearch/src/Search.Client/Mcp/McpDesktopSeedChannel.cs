using System.Security.Cryptography;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Search.Client;

// A future desktop-owned Host can receive its seed on inherited stdin. The
// sender keeps the channel open so EOF also signals loss of the desktop owner.
// No secret is placed in an argument, environment variable, JSON or file.
internal static class McpDesktopSeedChannel
{
    internal static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> seed, CancellationToken token)
    {
        if (seed.Length != 32) throw new ArgumentException("Invalid desktop seed.", nameof(seed));
        await stream.WriteAsync(seed, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    // The caller owns the returned buffer and must zero it after initialization.
    internal static async Task<byte[]> ReadAsync(Stream stream, CancellationToken token)
    {
        var seed = new byte[32];
        try { await stream.ReadExactlyAsync(seed, token).ConfigureAwait(false); return seed; }
        catch { CryptographicOperations.ZeroMemory(seed); throw; }
    }

    // EOF and unexpected extra bytes both invalidate the desktop authority.
    internal static async Task ObserveEndAsync(Stream stream, CancellationToken token)
    {
        var extra = new byte[1];
        try { _ = await stream.ReadAsync(extra, token).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(extra); }
    }

    // Console standard input can wrap a synchronous Windows pipe whose pending
    // read does not reliably honor cancellation. Poll the OS pipe instead so Host
    // shutdown never depends on canceling such a read.
    [SupportedOSPlatform("windows")]
    internal static async Task<byte[]> ReadStandardInputAsync(Stream input, CancellationToken token)
    {
        var handle = StandardPipe();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var available = Available(handle);
            if (available < 0) throw new EndOfStreamException("Desktop channel closed before its seed.");
            if (available >= 32) return await ReadAsync(input, token).ConfigureAwait(false);
            await Task.Delay(50, token).ConfigureAwait(false);
        }
    }

    [SupportedOSPlatform("windows")]
    internal static async Task ObserveStandardInputEndAsync(CancellationToken token)
    {
        var handle = StandardPipe();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (Available(handle) != 0) return; // EOF or unexpected extra bytes.
            await Task.Delay(100, token).ConfigureAwait(false);
        }
    }

    [SupportedOSPlatform("windows")]
    private static IntPtr StandardPipe()
    {
        var handle = GetStdHandle(-10);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1) || GetFileType(handle) != 3)
            throw new IOException("Desktop owner channel is not a pipe.");
        return handle;
    }

    [SupportedOSPlatform("windows")]
    private static long Available(IntPtr handle)
    {
        if (PeekNamedPipe(handle, IntPtr.Zero, 0, out _, out var count, out _)) return count;
        var code = Marshal.GetLastPInvokeError();
        if (code is 109 or 232 or 233) return -1; // Broken, closing or disconnected pipe.
        throw new IOException("Desktop owner channel cannot be inspected.", new Win32Exception(code));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int standardHandle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekNamedPipe(IntPtr pipe, IntPtr buffer, uint size, out uint bytesRead, out uint available, out uint left);
}
