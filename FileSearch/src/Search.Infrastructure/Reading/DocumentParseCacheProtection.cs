using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Search.Infrastructure.Reading;

// Current-user Windows protection provides confidentiality and integrity.
// This module does not save credentials, invoke UI, or share protection keys
// with MCP/session modules. It contains no filesystem operations.
internal static class DocumentParseCacheProtection
{
    internal const int MaximumBytes = DocumentParseCacheRecord.MaximumBytes + 64 * 1024;
    private const uint UiForbidden = 1;
    private static readonly byte[] Zeroes = new byte[4096];
    private static ReadOnlySpan<byte> Purpose => "FileSearch.DocumentParseCache.v2"u8;

    internal static byte[] Protect(DocumentParseKey key, ParsedDocument value, DateTimeOffset created, DateTimeOffset expires,
        CancellationToken token = default)
    {
        var plain = DocumentParseCacheRecord.Encode(key, value, created, expires, token);
        try
        {
            token.ThrowIfCancellationRequested();
            var bytes = Transform(plain, protect: true);
            try { token.ThrowIfCancellationRequested(); return bytes; }
            catch { CryptographicOperations.ZeroMemory(bytes); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static ParsedDocument? Unprotect(byte[] bytes, DocumentParseKey expected, DateTimeOffset now,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is < 1 or > MaximumBytes) throw Invalid();
        token.ThrowIfCancellationRequested();
        var plain = Transform(bytes, protect: false);
        try { token.ThrowIfCancellationRequested(); return DocumentParseCacheRecord.Decode(plain, expected, now, token); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static StoredDocumentParse Inspect(byte[] bytes, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is < 1 or > MaximumBytes) throw Invalid();
        token.ThrowIfCancellationRequested();
        var plain = Transform(bytes, protect: false);
        try { return DocumentParseCacheRecord.Inspect(plain, token); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static byte[] Transform(byte[] input, bool protect)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (input.Length is < 1 || input.Length > (protect ? DocumentParseCacheRecord.MaximumBytes : MaximumBytes)) throw Invalid();
        var source = new Blob(); var entropy = new Blob(); var result = new Blob();
        try
        {
            source = Allocate(input);
            entropy = Allocate(Purpose.ToArray());
            var success = protect
                ? CryptProtectData(ref source, null, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out result)
                : CryptUnprotectData(ref source, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out result);
            if (!success)
            {
                var error = Marshal.GetLastWin32Error();
                if (error is 8 or 14) throw new OutOfMemoryException("文档缓存本机保护资源不足。", new System.ComponentModel.Win32Exception(error));
                throw Invalid();
            }
            if (result.Data == IntPtr.Zero || result.Length < 1 ||
                result.Length > (protect ? MaximumBytes : DocumentParseCacheRecord.MaximumBytes)) throw Invalid();
            var bytes = new byte[result.Length];
            try { Marshal.Copy(result.Data, bytes, 0, bytes.Length); return bytes; }
            catch { CryptographicOperations.ZeroMemory(bytes); throw; }
        }
        finally
        {
            try { Free(source); }
            finally
            {
                try { Free(entropy); }
                finally
                {
                    if (result.Data != IntPtr.Zero)
                    {
                        try { if (result.Length is > 0 and <= MaximumBytes) Zero(result.Data, result.Length); }
                        finally { _ = LocalFree(result.Data); }
                    }
                }
            }
        }
    }

    private static Blob Allocate(byte[] input)
    {
        var memory = Marshal.AllocHGlobal(input.Length);
        try { Marshal.Copy(input, 0, memory, input.Length); return new() { Data = memory, Length = input.Length }; }
        catch
        {
            try { Zero(memory, input.Length); }
            finally { Marshal.FreeHGlobal(memory); }
            throw;
        }
    }
    private static void Free(Blob value)
    {
        if (value.Data == IntPtr.Zero) return;
        try { Zero(value.Data, value.Length); }
        finally { Marshal.FreeHGlobal(value.Data); }
    }
    private static void Zero(IntPtr data, int length)
    {
        for (var offset = 0; offset < length; offset += Zeroes.Length)
            Marshal.Copy(Zeroes, 0, IntPtr.Add(data, offset), Math.Min(Zeroes.Length, length - offset));
    }
    private static InvalidDataException Invalid() => new("文档解析缓存无法验证或解密。");
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, ref Blob entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern IntPtr LocalFree(IntPtr memory);
}

