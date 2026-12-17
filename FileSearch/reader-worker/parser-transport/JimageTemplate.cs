using System.Buffers.Binary;
using System.IO.Compression;
using static TemplateFrames;

internal static class JimageTemplate
{
    // OpenJDK CompressedResourceHeader: magic, compressed and plain lengths, name/content offsets, terminal flag.
    private const int HeaderSize = 29;
    private const int ResourceLimit = 538_971;

    internal static long Write(Stream source, Stream output)
    {
        var image = new byte[checked((int)source.Length)];
        source.ReadExactly(image);
        var buffer = new byte[65_536];
        var magic = "FSIMG01\0"u8;
        output.Write(magic);
        long written = magic.Length;
        var cursor = 0;
        ReadOnlySpan<byte> marker = [0xfa, 0xfa, 0xfe, 0xca];
        while (cursor < image.Length)
        {
            var distance = image.AsSpan(cursor).IndexOf(marker);
            if (distance < 0) break;
            var start = cursor + distance;
            if (image.Length - start < HeaderSize) throw new InvalidDataException("Truncated jimage resource header.");
            var header = image.AsSpan(start, HeaderSize);
            var size = BinaryPrimitives.ReadInt64LittleEndian(header[4..]);
            var plain = BinaryPrimitives.ReadInt64LittleEndian(header[12..]);
            var first = start + HeaderSize;
            if (size < 1 || size > image.Length - first || plain is < 1 or > ResourceLimit ||
                BinaryPrimitives.ReadInt32LittleEndian(header[24..]) != -1 || header[28] != 1)
                throw new InvalidDataException("Unexpected resource in locked jlink zip-9 image.");
            written += WriteLiteral(source, output, cursor, first - cursor, buffer);
            WriteFrameLength(output, -(int)plain);
            using var packed = new MemoryStream(image, first, (int)size, writable: false);
            using var decoder = new ZLibStream(packed, CompressionMode.Decompress);
            CopyBytes(decoder, output, (int)plain, buffer);
            if (decoder.ReadByte() != -1) throw new InvalidDataException("Expanded jimage resource exceeds its bound.");
            written += sizeof(int) + plain;
            cursor = first + (int)size;
        }
        written += WriteLiteral(source, output, cursor, image.Length - cursor, buffer);
        WriteFrameLength(output, 0);
        return written + sizeof(int);
    }
}
