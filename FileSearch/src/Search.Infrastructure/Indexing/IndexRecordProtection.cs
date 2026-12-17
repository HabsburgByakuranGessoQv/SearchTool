using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Search.Infrastructure.Indexing;

internal enum IndexProtectedRecord { Generation, Receipt }

// Index-local crypto only. Receipt and payload have separate authenticated purposes.
internal static class IndexRecordProtection
{
    private const uint UiForbidden = 1;
    private static readonly byte[] Zeroes = new byte[4096];
    private static ReadOnlySpan<byte> Purpose(IndexProtectedRecord kind) => kind switch
    {
        IndexProtectedRecord.Generation => "FileSearch.BodyIndex.Generation.v1"u8,
        IndexProtectedRecord.Receipt => "FileSearch.BodyIndex.Receipt.v1"u8,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static byte[] Transform(byte[] input, IndexProtectedRecord kind, bool protect)
    {
        var maximumPlain = kind switch { IndexProtectedRecord.Generation => IndexGenerationCodec.MaximumBytes, IndexProtectedRecord.Receipt => IndexCommitReceipt.PlainBytes, _ => throw new ArgumentOutOfRangeException(nameof(kind)) };
        var maximumProtected = checked(maximumPlain + 64 * 1024);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (input.Length is < 1 || input.Length > (protect ? maximumPlain : maximumProtected)) throw Invalid();
        var source = new Blob(); var entropy = new Blob(); var result = new Blob();
        try
        {
            source = Allocate(input); entropy = Allocate(Purpose(kind).ToArray());
            var success = protect
                ? CryptProtectData(ref source, null, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out result)
                : CryptUnprotectData(ref source, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out result);
            if (!success)
            {
                var error = Marshal.GetLastWin32Error();
                if (error is 8 or 14) throw new OutOfMemoryException("索引本机保护资源不足。", new Win32Exception(error));
                throw Invalid();
            }
            if (result.Data == IntPtr.Zero || result.Length < 1 ||
                result.Length > (protect ? maximumProtected : maximumPlain)) throw Invalid();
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
                        try { if (result.Length > 0 && result.Length <= maximumProtected) Zero(result.Data, result.Length); }
                        finally { _ = LocalFree(result.Data); }
                    }
                }
            }
        }
    }

    private static Blob Allocate(byte[] bytes)
    {
        var memory = Marshal.AllocHGlobal(bytes.Length);
        try { Marshal.Copy(bytes, 0, memory, bytes.Length); return new() { Data = memory, Length = bytes.Length }; }
        catch
        {
            try { Zero(memory, bytes.Length); }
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
    private static void Zero(IntPtr pointer, int length)
    {
        for (var offset = 0; offset < length; offset += Zeroes.Length)
            Marshal.Copy(Zeroes, 0, IntPtr.Add(pointer, offset), Math.Min(Zeroes.Length, length - offset));
    }
    private static InvalidDataException Invalid() => new("本机索引记录无法验证或解密。");
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, ref Blob entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern IntPtr LocalFree(IntPtr pointer);
}
