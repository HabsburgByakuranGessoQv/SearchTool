using System.Buffers.Binary;
using System.Text;

namespace Search.Infrastructure.Discovery;

/// <summary>A decoded spelling, never permission to open or follow a link.</summary>
internal sealed record ReparseTargetDescriptor(string Target, bool Relative, bool Junction)
{
    private const uint MountPointTag = 0xA0000003;
    private const uint SymbolicLinkTag = 0xA000000C;
    private static readonly Encoding Unicode = new UnicodeEncoding(false, false, true);

    // Input is the exact returned FSCTL_GET_REPARSE_POINT byte range, not buffer capacity.
    // Pure parsing deliberately has no filesystem, drive resolution, or target probing dependency.
    internal static ReparseTargetDescriptor Decode(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length is < 8 or > 16384) throw Invalid();
        var tag = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        var junction = tag == MountPointTag;
        if (!junction && tag != SymbolicLinkTag) throw Invalid();
        var bodyLength = BinaryPrimitives.ReadUInt16LittleEndian(buffer[4..]);
        var header = junction ? 8 : 12;
        if (bodyLength < header || bodyLength + 8 != buffer.Length ||
            BinaryPrimitives.ReadUInt16LittleEndian(buffer[6..]) != 0) throw Invalid();
        var body = buffer[8..];
        var flags = junction ? 0u : BinaryPrimitives.ReadUInt32LittleEndian(body[8..]);
        if (flags > 1) throw Invalid();
        var paths = body[header..];
        var substitute = ReadName(paths, body, 0);
        // The print name is untrusted display text and never used as a fallback target.
        _ = ReadName(paths, body, 4);
        var relative = flags == 1;
        var target = relative ? RelativeSpelling(substitute) : AbsoluteSpelling(substitute);
        return new(target, relative, junction);
    }

    private static string ReadName(ReadOnlySpan<byte> paths, ReadOnlySpan<byte> fields, int offset)
    {
        var start = BinaryPrimitives.ReadUInt16LittleEndian(fields[offset..]);
        var length = BinaryPrimitives.ReadUInt16LittleEndian(fields[(offset + 2)..]);
        if ((start & 1) != 0 || (length & 1) != 0 || start > paths.Length || length > paths.Length - start)
            throw Invalid();
        try
        {
            var text = Unicode.GetString(paths.Slice(start, length));
            if (text.Any(character => char.IsControl(character))) throw Invalid();
            return text;
        }
        catch (DecoderFallbackException error) { throw new InvalidDataException("链接目标编码无效。", error); }
    }

    private static string AbsoluteSpelling(string spelling)
    {
        // Reject UNC, volume GUID, device aliases and drive-relative spellings before any OS lookup.
        if (!spelling.StartsWith(@"\??\", StringComparison.Ordinal)) throw Invalid();
        var target = spelling[4..];
        if (target.Length < 3 || !char.IsAsciiLetter(target[0]) || target[1] != ':' || target[2] != '\\')
            throw Invalid();
        ValidateComponents(target[3..], false);
        return target;
    }

    private static string RelativeSpelling(string spelling)
    {
        if (spelling.Length == 0 || spelling[0] == '\\') throw Invalid();
        ValidateComponents(spelling, true);
        return spelling;
    }

    private static void ValidateComponents(string tail, bool relative)
    {
        if (tail.IndexOfAny(['/', ':', '*', '?', '"', '<', '>', '|']) >= 0) throw Invalid();
        if (tail.Length == 0) return; // An absolute drive root is a spelling, not an approved scope.
        foreach (var part in tail.Split('\\'))
        {
            if (relative && part is "." or "..") continue;
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')) throw Invalid();
        }
    }

    private static InvalidDataException Invalid() => new("链接目标结构或路径类型不受支持；未跟随目标。");
}
