using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Search.Application;

// In-memory codec only. Unprotecting a record never enables or grants MCP access.
// DPAPI does not prevent replay of an older valid record; reauthorization is required.
internal static class McpGrantProtection
{
    private const int HeaderBytes = 40;
    private const int MaximumProtectedBytes = McpGrantSnapshot.MaxBytes + 64 * 1024;
    private const uint UiForbidden = 1;
    private static ReadOnlySpan<byte> Magic => "FSMCPG01"u8;

    internal static byte[] Protect(McpGrantSnapshot.Entry[] entries)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var payload = McpGrantSnapshot.Serialize(entries);
        var plain = new byte[HeaderBytes + payload.Length];
        try
        {
            Magic.CopyTo(plain);
            SHA256.HashData(payload).CopyTo(plain, 8);
            payload.CopyTo(plain, HeaderBytes);
            return Transform(plain, protect: true);
        }
        finally { CryptographicOperations.ZeroMemory(payload); CryptographicOperations.ZeroMemory(plain); }
    }

    internal static McpGrantSnapshot.Entry[] Unprotect(byte[] protectedBytes)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        ArgumentNullException.ThrowIfNull(protectedBytes);
        if (protectedBytes.Length is < 1 or > MaximumProtectedBytes) throw Invalid();
        var plain = Transform(protectedBytes, protect: false);
        try
        {
            if (plain.Length < HeaderBytes || plain.Length > HeaderBytes + McpGrantSnapshot.MaxBytes ||
                !plain.AsSpan(0, 8).SequenceEqual(Magic)) throw Invalid();
            var payload = plain.AsMemory(HeaderBytes);
            var hash = SHA256.HashData(payload.Span);
            try { if (!CryptographicOperations.FixedTimeEquals(plain.AsSpan(8, 32), hash)) throw Invalid(); }
            finally { CryptographicOperations.ZeroMemory(hash); }
            return McpGrantSnapshot.Parse(payload);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static byte[] Transform(byte[] input, bool protect)
    {
        var source = new Blob { Length = input.Length, Data = Marshal.AllocHGlobal(input.Length) };
        var result = new Blob();
        try
        {
            Marshal.Copy(input, 0, source.Data, input.Length);
            var okay = protect ? CryptProtectData(ref source, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out result)
                : CryptUnprotectData(ref source, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out result);
            if (!okay || result.Data == IntPtr.Zero || result.Length < 1 ||
                result.Length > (protect ? MaximumProtectedBytes : HeaderBytes + McpGrantSnapshot.MaxBytes)) throw Invalid();
            var bytes = new byte[result.Length]; Marshal.Copy(result.Data, bytes, 0, bytes.Length); return bytes;
        }
        finally
        {
            if (source.Data != IntPtr.Zero) { Zero(source.Data, source.Length); Marshal.FreeHGlobal(source.Data); }
            if (result.Data != IntPtr.Zero)
            {
                if (result.Length is > 0 and <= MaximumProtectedBytes) Zero(result.Data, result.Length);
                _ = LocalFree(result.Data);
            }
        }
    }

    private static void Zero(IntPtr data, int length)
    {
        var buffer = new byte[Math.Min(length, 4096)];
        for (var offset = 0; offset < length; offset += buffer.Length)
            Marshal.Copy(buffer, 0, IntPtr.Add(data, offset), Math.Min(buffer.Length, length - offset));
    }
    private static InvalidDataException Invalid() => new("AI 授权记录无法确认。");
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
