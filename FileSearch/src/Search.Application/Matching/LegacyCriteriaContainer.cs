using System.Buffers.Binary;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Search.Contracts;

namespace Search.Application;

// Only unwraps the observed 8.5 container; it does not interpret or discard criteria.
internal static class LegacyCriteriaContainer
{
    private static readonly byte[] Header = Convert.FromHexString(
        "000800000000008000000080130000803C0063006600670020007600650072003D002200320022003E003C002F006300660067003E00");

    internal static bool IsContainer(ReadOnlyMemory<byte> bytes) => bytes.Span.StartsWith(Header);

    internal static XDocument Read(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > SavedScanConditionsContract.MaximumBytes || bytes.Length < Header.Length + sizeof(int) ||
            !bytes.Span.StartsWith(Header)) throw Invalid();
        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.Span.Slice(Header.Length, sizeof(int)));
        if (length <= 0 || length != bytes.Length - Header.Length - sizeof(int)) throw Invalid();
        try
        {
            var xml = new UTF8Encoding(false, true).GetString(bytes.Span[(Header.Length + sizeof(int))..]);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = SavedScanConditionsContract.MaximumBytes
            };
            // Bound nesting before building a tree for later field conversion.
            using (var checkText = new StringReader(xml))
            using (var check = XmlReader.Create(checkText, settings))
                while (check.Read()) if (check.Depth > 64) throw Invalid();
            using var text = new StringReader(xml);
            using var reader = XmlReader.Create(text, settings);
            var document = XDocument.Load(reader);
            if (document.Root is not { Name.NamespaceName.Length: 0, Name.LocalName: "cfg" } root ||
                root.Elements("section").Count(section => (string?)section.Attribute("name") == "SearchCriteria") != 1)
                throw Invalid();
            return document;
        }
        catch (Exception error) when (error is XmlException or DecoderFallbackException)
        { throw new ArgumentException("原软件条件文件损坏或无法识别。", error); }
    }

    private static ArgumentException Invalid() => new("原软件条件文件损坏或无法识别。");
}
