using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static TemplateFrames;

var jimage = args is ["--jimage", _, _, _];
if (jimage) args = args[1..];
if (args is not [var sourcePath, var outputPath, var expectedHash] || expectedHash.Length != (jimage ? 64 : 128))
{
    Console.Error.WriteLine("Usage: ParserTransportBuild <source.jar> <output.br> <upstream SHA-512> or --jimage <modules> <output.br> <SHA-256>");
    return 2;
}

var temporary = outputPath + "." + Guid.NewGuid().ToString("N") + ".partial";
var ownsTemporary = false;
try
{
    using var source = File.OpenRead(sourcePath);
    var sourceHash = jimage ? SHA256.HashData(source) : SHA512.HashData(source);
    if (!Convert.ToHexString(sourceHash).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Reader transport source differs from the component lock.");
    source.Position = 0;
    var restoredSha256 = Convert.ToHexStringLower(SHA256.HashData(source));
    source.Position = 0;
    long decodedBytes;
    using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    {
        ownsTemporary = true;
        if (jimage)
        {
            using var brotli = new BrotliStream(output, new BrotliCompressionOptions { Quality = 9 }, leaveOpen: true);
            decodedBytes = JimageTemplate.Write(source, brotli);
        }
        else
        {
            using var brotli = new BrotliStream(output, new BrotliCompressionOptions { Quality = 10 }, leaveOpen: true);
            decodedBytes = ExactJarTemplate.Write(source, brotli);
        }
    }

    string compressedSha256;
    long compressedBytes;
    using (var packed = File.OpenRead(temporary))
    {
        compressedBytes = packed.Length;
        compressedSha256 = Convert.ToHexStringLower(SHA256.HashData(packed));
    }
    File.Move(temporary, outputPath);
    ownsTemporary = false;
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        codec = jimage ? "jimage-template-brotli-v1" : "jar-template-brotli-v1", compressedBytes, compressedSha256,
        restoredBytes = source.Length, restoredSha256, decodedBytes, encoderRuntime = Environment.Version.ToString()
    }));
    return 0;
}
finally
{
    if (ownsTemporary) File.Delete(temporary);
}

// Reads the locked single-disk JAR, keeping its original ZIP-level bytes in literal records.
// ZipArchive decodes member data; the local offsets locate the marked spans within the raw input.
internal static class ExactJarTemplate
{
    private const int DeflateFrameLimit = 538_971;
    private const int ZipFlags = 0x0808;
    private const int ZipDeflateMethod = 8;

    internal static long Write(Stream source, Stream output)
    {
        using var jar = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        var buffer = new byte[65_536];
        Span<byte> header = stackalloc byte[30];
        Span<byte> descriptor = stackalloc byte[16];
        Span<byte> name = stackalloc byte[1024];
        const int overhead = sizeof(int);
        var magic = "FSJAR02\0"u8;
        output.Write(magic);
        long written = magic.Length;
        long localOffset = 0;
        long literalStart = 0;
        foreach (var entry in jar.Entries)
        {
            source.Position = localOffset;
            source.ReadExactly(header);
            var nameLength = U16(header, 26);
            var extraLength = U16(header, 28);
            Require(U32(header, 0) == 0x04034B50 && U16(header, 6) == ZipFlags && U16(header, 8) == ZipDeflateMethod &&
                    nameLength is > 0 and <= 1024 && entry.Length is >= 0 and <= DeflateFrameLimit);
            source.ReadExactly(name[..nameLength]);
            Require(name[..nameLength].SequenceEqual(Encoding.UTF8.GetBytes(entry.FullName)));
            var dataOffset = source.Position + extraLength;
            var dataEnd = dataOffset + entry.CompressedLength;
            source.Position = dataEnd;
            source.ReadExactly(descriptor);
            Require(U32(descriptor, 0) == 0x08074B50 && U32(descriptor, 4) == entry.Crc32 &&
                    U32(descriptor, 8) == entry.CompressedLength && U32(descriptor, 12) == entry.Length);
            localOffset = source.Position;

            // A zero frame terminates the stream. Empty DEFLATE members stay in the literal span.
            if (entry.Length == 0) continue;
            written += WriteLiteral(source, output, literalStart, dataOffset - literalStart, buffer);
            WriteFrameLength(output, -(int)entry.Length);
            using (var content = entry.Open())
            {
                CopyBytes(content, output, (int)entry.Length, buffer);
                Require(content.ReadByte() == -1);
            }
            written += overhead + entry.Length;
            literalStart = dataEnd;
        }

        source.Position = localOffset;
        source.ReadExactly(header[..4]);
        Require(U32(header, 0) == 0x02014B50);
        written += WriteLiteral(source, output, literalStart, source.Length - literalStart, buffer);
        WriteFrameLength(output, 0);
        return written + overhead;
    }

    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Unexpected entry layout in the locked upstream parser JAR.");
    }
}

internal static class TemplateFrames
{
    private const int LiteralFrameLimit = 1_048_576;

    internal static long WriteLiteral(Stream source, Stream output, long start, long length, byte[] buffer)
    {
        source.Position = start;
        long written = 0;
        while (length > 0)
        {
            var chunkBytes = (int)Math.Min(length, LiteralFrameLimit);
            WriteFrameLength(output, chunkBytes);
            CopyBytes(source, output, chunkBytes, buffer);
            length -= chunkBytes;
            written += sizeof(int) + chunkBytes;
        }
        return written;
    }

    internal static void CopyBytes(Stream source, Stream output, int length, byte[] buffer)
    {
        while (length > 0)
        {
            var chunk = buffer.AsSpan(0, Math.Min(length, buffer.Length));
            source.ReadExactly(chunk);
            output.Write(chunk);
            length -= chunk.Length;
        }
    }

    internal static void WriteFrameLength(Stream output, int length)
    {
        Span<byte> encoded = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(encoded, length);
        output.Write(encoded);
    }
}
