using System.Buffers.Binary;
using System.Text;

namespace Search.Infrastructure.Discovery;

internal sealed record ReparseDirectoryEntry(string Name, ulong FileIdLow, ulong FileIdHigh,
    long Size, FileAttributes Attributes, uint ReparseTag);

/// <summary>FILE_ID_EXTD_DIR_INFO decoder. Entries are hints, never permission or stable file proofs.</summary>
internal static class ReparseDirectoryPage
{
    internal const int BufferBytes = 65536;
    internal static ReparseDirectoryEntry[] Decode(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length is < 90 or > BufferBytes) throw Invalid();
        var entries = new List<ReparseDirectoryEntry>();
        var offset = 0; var count = 0;
        while (true)
        {
            if (++count > 728 || buffer.Length - offset < 90) throw Invalid();
            var record = buffer[offset..];
            var next = BinaryPrimitives.ReadUInt32LittleEndian(record);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(record[60..]);
            if (length is < 2 or > 510 || (length & 1) != 0 || length > record.Length - 88) throw Invalid();
            var used = checked(88 + (int)length);
            if (next != 0 && (next < used || (next & 7) != 0 || next > record.Length - 90)) throw Invalid();
            string name;
            try { name = new UnicodeEncoding(false, false, true).GetString(record.Slice(88, (int)length)); }
            catch (DecoderFallbackException error) { throw new InvalidDataException("链接目录名称不是有效UTF-16。", error); }
            var size = BinaryPrimitives.ReadInt64LittleEndian(record[40..]);
            var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(record[56..]);
            var low = BinaryPrimitives.ReadUInt64LittleEndian(record[72..]);
            var high = BinaryPrimitives.ReadUInt64LittleEndian(record[80..]);
            if (size < 0 || (low == 0 && high == 0)) throw Invalid();
            if (name is not ("." or ".."))
            {
                if (name.Contains('\\') || name.Contains('/')) throw Invalid();
                _ = ReparseSourceSpelling.Components(@"C:\scope\" + name);
                // The tag is undefined for ordinary entries and must not influence routing.
                var tag = attributes.HasFlag(FileAttributes.ReparsePoint)
                    ? BinaryPrimitives.ReadUInt32LittleEndian(record[68..]) : 0;
                entries.Add(new(name, low, high, size, attributes, tag));
            }
            if (next == 0) return entries.ToArray();
            offset = checked(offset + (int)next);
        }
    }
    private static InvalidDataException Invalid() => new("链接目录枚举结构无效，不能作为完整发现结果。");
}
