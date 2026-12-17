using System.Buffers.Binary;
using System.ComponentModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Search.Infrastructure.Reading;

[SupportedOSPlatform("windows")]
internal sealed record ReaderDeflateTemplate(
    string Path, string Codec, int OriginalBytes, string OriginalSha256,
    int StoredBytes, string StoredSha256, int ExpandedBytes, string Signature, int Level, bool RawDeflate)
{
    internal static readonly ReaderDeflateTemplate Jar = new(
        ReaderAssetLayout.ParserJarName, "jar-template-brotli-v1", 64_409_003,
        "F29D4E0D2CFF1FC32396F6AC5CE436DFC7B19F9303D3B899E1F56FDE85711C96",
        26_655_466, "393C5AE804E27DB80B6CDC0EE68689A514D0067C102F94FE68854130634AABB0",
        151_364_506, "FSJAR02\0", 6, true);
    internal static readonly ReaderDeflateTemplate PreviousJar = Jar with
    {
        StoredBytes = 34_533_764,
        StoredSha256 = "825D8CABB70155E440E9D9B83A801E92A364E0F97D6468CCCE84B0A8CE4F7AF0"
    };
    internal static readonly ReaderDeflateTemplate Modules = new(
        "jre/lib/modules", "jimage-template-brotli-v1", 26_975_422,
        "7C95C464BC80E7CCD4D188B3B6C081F89103E5D2F463EF11B74E834A8DB58F6B",
        13_572_415, "4AF76C4A48EB10997A44A18CF99640A3F040496E65C9839A23CBA0961C534F92",
        59_476_068, "FSIMG01\0", 9, false);
    private static readonly ReaderDeflateTemplate[] Known = [Jar, PreviousJar, Modules];
    internal const string LibraryPath = "codec/zlib1.dll";
    internal const int LibraryBytes = 190_835;
    internal const string LibrarySha256 = "AA658771FB152B095EDA1614D8BDE798EFB92324B6F4A0C99C743CD96B67AC90";
    private const int MaximumLiteral = 1_048_576;
    private const int MaximumDeflateInput = 538_971;
    private const uint SearchSystem32 = 0x800;

    internal static ReaderDeflateTemplate? Match(string path, string? codec, long bytes, string sha256,
        long storedBytes, string storedSha256, long expandedBytes) =>
        Array.Find(Known, item => item.Path == path && item.Codec == codec && item.OriginalBytes == bytes &&
            item.StoredBytes == storedBytes && item.ExpandedBytes == expandedBytes &&
            item.OriginalSha256.Equals(sha256, StringComparison.OrdinalIgnoreCase) &&
            item.StoredSha256.Equals(storedSha256, StringComparison.OrdinalIgnoreCase));

    internal static async Task VerifyLibraryAsync(FileStream library, CancellationToken token)
    {
        if (library.Length != LibraryBytes ||
            Convert.ToHexString(await SHA256.HashDataAsync(library, token).ConfigureAwait(false)) != LibrarySha256)
            throw new InvalidDataException("Reader compression library identity differs.");
    }

    internal async Task RestoreAsync(string libraryPath, FileStream library, Stream encoded, Stream output,
        long expandedBytes, long outputBytes, CancellationToken token)
    {
        await VerifyLibraryAsync(library, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var module = LoadLibraryExW(libraryPath, IntPtr.Zero, SearchSystem32);
        if (module == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            var actualPath = new StringBuilder(32768);
            var pathLength = GetModuleFileNameW(module, actualPath, actualPath.Capacity);
            if (pathLength == 0 || pathLength >= actualPath.Capacity ||
                !string.Equals(actualPath.ToString(), libraryPath, StringComparison.Ordinal))
                throw new IOException("Loaded Reader compression library path differs.");
            var compress = Export<Compress>(module, "compress2");
            var bound = Export<Bound>(module, "compressBound")(MaximumDeflateInput);
            if (bound is < MaximumDeflateInput or > MaximumDeflateInput + 1024)
                throw new InvalidDataException("Unexpected Reader compression bound.");
            using var decoded = new BrotliStream(encoded, CompressionMode.Decompress, leaveOpen: true);
            await RestoreFramesAsync(decoded, output, expandedBytes, outputBytes, compress, checked((int)bound), token).ConfigureAwait(false);
        }
        catch (EndOfStreamException error) { throw new InvalidDataException("Reader parser template is truncated.", error); }
        finally { NativeLibrary.Free(module); }
    }

    private async Task RestoreFramesAsync(Stream input, Stream output, long expandedBytes, long outputBytes,
        Compress compress, int outputBound, CancellationToken token)
    {
        var buffer = new byte[MaximumLiteral];
        var compressed = new byte[outputBound];
        var size = new byte[4];
        long read = 0, written = 0;
        await ReadExactlyAsync(buffer.AsMemory(0, 8)).ConfigureAwait(false);
        if (!buffer.AsSpan(0, 8).SequenceEqual(Encoding.ASCII.GetBytes(Signature)))
            throw new InvalidDataException("Invalid Reader parser template signature.");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            await ReadExactlyAsync(size).ConfigureAwait(false);
            var record = BinaryPrimitives.ReadInt32LittleEndian(size);
            if (record == 0) break;
            if (record > MaximumLiteral || record < -MaximumDeflateInput)
                throw new InvalidDataException("Reader parser frame exceeds its bound.");
            var count = Math.Abs(record);
            await ReadExactlyAsync(buffer.AsMemory(0, count)).ConfigureAwait(false);
            ReadOnlyMemory<byte> bytes = buffer.AsMemory(0, count);
            if (record < 0)
            {
                var used = (uint)compressed.Length;
                if (compress(compressed, ref used, buffer, (uint)count, Level) != 0 || used < 6 || used > compressed.Length)
                    throw new InvalidDataException("Reader compressor failed to restore a frame.");
                // ZIP members store raw DEFLATE. jlink resources also store the zlib header and checksum.
                bytes = RawDeflate ? compressed.AsMemory(2, checked((int)used - 6)) : compressed.AsMemory(0, (int)used);
            }
            if (bytes.Length > outputBytes - written)
                throw new InvalidDataException("Reconstructed Reader parser exceeds its bound.");
            await output.WriteAsync(bytes, token).ConfigureAwait(false);
            written += bytes.Length;
        }
        if (read != expandedBytes || await input.ReadAsync(size.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
            throw new InvalidDataException("Reader parser template length differs.");
        if (written != outputBytes) throw new InvalidDataException("Reconstructed Reader parser length differs.");

        async ValueTask ReadExactlyAsync(Memory<byte> bytes)
        {
            if (bytes.Length > expandedBytes - read)
                throw new InvalidDataException("Reader parser template exceeds its bound.");
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            read += bytes.Length;
        }
    }

    private static T Export<T>(IntPtr module, string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint Bound(uint input);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Compress([Out] byte[] output, ref uint outputLength, [In] byte[] input, uint inputLength, int level);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string path, IntPtr reserved, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int GetModuleFileNameW(IntPtr module, StringBuilder path, int capacity);
}
