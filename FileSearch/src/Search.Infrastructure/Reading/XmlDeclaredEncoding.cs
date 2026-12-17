using System.Text;

namespace Search.Infrastructure.Reading;

// This is encoding selection for source-text search, not an XML parser. It never
// resolves entities, reads a DTD, strips markup or opens a referenced resource.
internal static class XmlDeclaredEncoding
{
    internal sealed record Selection(Encoding? Encoding, int Bom, string? Error);

    internal static Selection? Read(string path, ReadOnlySpan<byte> sample, Encoding? marked, int bom)
    {
        var extension = Path.GetExtension(path);
        if (!new[] { ".xml", ".svg", ".config" }.Contains(extension, StringComparer.OrdinalIgnoreCase)) return null;
        // Only a literal XML declaration signature can select BOM-less UTF-16.
        // NUL distribution in arbitrary text is not an encoding heuristic.
        var signature = marked;
        if (signature is null && sample.StartsWith(new byte[] { 0x3c, 0, 0x3f, 0, 0x78, 0, 0x6d, 0 }))
            signature = new UnicodeEncoding(false, false, true);
        else if (signature is null && sample.StartsWith(new byte[] { 0, 0x3c, 0, 0x3f, 0, 0x78, 0, 0x6d }))
            signature = new UnicodeEncoding(true, false, true);
        string prefix;
        try
        {
            var bytes = sample[bom..Math.Min(sample.Length, bom + 4096)];
            if (signature is null) prefix = Encoding.Latin1.GetString(bytes);
            else
            {
                var chars = new char[4096];
                var count = signature.GetDecoder().GetChars(bytes, chars, flush: false);
                prefix = new string(chars, 0, count);
            }
        }
        catch (DecoderFallbackException) { return null; } // Existing strict BOM reader owns decoding errors.
        if (!prefix.StartsWith("<?xml", StringComparison.Ordinal) || prefix.Length < 6 || !Space(prefix[5])) return null;
        var end = prefix.IndexOf("?>", StringComparison.Ordinal);
        if (end < 0 || end > 1024) return Bad("XML编码声明未结束或超过1024字符，未猜测编码。");
        var declaration = prefix.AsSpan(5, end - 5);
        var fields = new List<KeyValuePair<string, string>>();
        var position = 0;
        while (position < declaration.Length)
        {
            if (!Space(declaration[position])) return Bad("XML编码声明字段格式无效。");
            while (position < declaration.Length && Space(declaration[position])) position++;
            if (position == declaration.Length) break;
            var start = position;
            while (position < declaration.Length && declaration[position] is >= 'a' and <= 'z') position++;
            var name = declaration[start..position].ToString();
            while (position < declaration.Length && Space(declaration[position])) position++;
            if (name.Length == 0 || position == declaration.Length || declaration[position++] != '=') return Bad("XML编码声明字段格式无效。");
            while (position < declaration.Length && Space(declaration[position])) position++;
            if (position == declaration.Length || declaration[position] is not ('\'' or '"')) return Bad("XML编码声明值必须使用引号。");
            var quote = declaration[position++]; start = position;
            while (position < declaration.Length && declaration[position] != quote) position++;
            if (position == declaration.Length || fields.Count == 3) return Bad("XML编码声明字段无效或过多。");
            fields.Add(new(name, declaration[start..position].ToString())); position++;
        }
        if (fields.Count == 0 || fields[0].Key != "version" || fields[0].Value is not ("1.0" or "1.1"))
            return Bad("XML声明缺少受支持的版本。");
        var index = 1; string? nameOfEncoding = null;
        if (index < fields.Count && fields[index].Key == "encoding") nameOfEncoding = fields[index++].Value;
        if (index < fields.Count && fields[index].Key == "standalone" && fields[index].Value is "yes" or "no") index++;
        if (index != fields.Count) return Bad("XML声明字段重复、顺序或值无效。");
        var selected = Select(nameOfEncoding, signature, marked is not null);
        if (selected is null) return Bad("XML声明使用尚未支持或缺少必要编码标记的编码；可明确选择源文本编码后重读。");
        if (signature is not null && signature.CodePage != selected.CodePage) return Bad("XML编码声明与文件字节顺序或编码标记冲突。");
        return new(selected, bom, null);
    }

    private static Encoding? Select(string? name, Encoding? marked, bool hasBom) => name?.ToLowerInvariant() switch
    {
        null => hasBom ? marked : new UTF8Encoding(false, true),
        "utf-8" => new UTF8Encoding(false, true),
        "utf-16" => hasBom && marked?.CodePage is 1200 or 1201 ? marked : null,
        "utf-32" => hasBom && marked?.CodePage is 12000 or 12001 ? marked : null,
        "utf-16le" => marked?.CodePage == 1200 ? marked : null,
        "utf-16be" => marked?.CodePage == 1201 ? marked : null,
        "utf-32le" => marked?.CodePage == 12000 ? marked : null,
        "utf-32be" => marked?.CodePage == 12001 ? marked : null,
        "gb18030" => Strict(54936),
        "gbk" => Strict(936),
        "gb2312" => Strict(20936),
        "windows-1252" => Strict(1252),
        "iso-8859-1" => Strict(28591),
        "us-ascii" => Strict(20127),
        _ => null
    };
    private static Encoding Strict(int page) => Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    private static bool Space(char value) => value is ' ' or '\t' or '\r' or '\n';
    private static Selection Bad(string message) => new(null, 0, message);
}
