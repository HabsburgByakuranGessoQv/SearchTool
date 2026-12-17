using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Search.Application;

internal enum LegacyCriteriaValueKind { Number, Text, Object, Opaque }

// These records describe the file, not runnable search conditions. In particular,
// a numeric zero may be a null value and must not be guessed to mean "disabled".
internal sealed record LegacyCriteriaField(string Name, LegacyCriteriaValueKind Kind, string OriginalXml,
    long? Number = null, string? Text = null, LegacyCriteriaDocument? Object = null);
internal sealed record LegacyCriteriaSection(string Name, ReadOnlyCollection<LegacyCriteriaField> Fields);

internal sealed record LegacyCriteriaDocument(ReadOnlyCollection<LegacyCriteriaSection> Sections)
{
    internal const int MaximumObjectDepth = 8;
    internal const int MaximumObjects = 256;
    internal const int MaximumSections = 512;
    internal const int MaximumFields = 8192;
    internal const int MaximumExpandedBytes = 4 * 1024 * 1024;

    internal static LegacyCriteriaDocument Read(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var outer = LegacyCriteriaContainer.Read(bytes);
        return new Reader(bytes.Length, token).Read(outer, 0);
    }

    private sealed class Reader(int originalBytes, CancellationToken token)
    {
        private int expandedBytes = originalBytes;
        private int objects;
        private int fields;
        private int sectionCount;

        internal LegacyCriteriaDocument Read(XDocument document, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > MaximumObjectDepth || ++objects > MaximumObjects || document.Nodes().OfType<XProcessingInstruction>().Any() ||
                document.Root is not { Name.NamespaceName.Length: 0, Name.LocalName: "cfg" } root ||
                root.Attributes().Count() != 1 || (string?)root.Attribute("ver") != "2")
                throw Invalid("配置版本、对象层级或对象数量无法确认。");
            TextOnlyWhitespace(root);
            var sections = new List<LegacyCriteriaSection>();
            var sectionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var section in root.Elements())
            {
                token.ThrowIfCancellationRequested();
                var name = (string?)section.Attribute("name");
                if (++sectionCount > MaximumSections || section.Name != "section" || section.Attributes().Count() != 1 ||
                    !Name(name) || !sectionNames.Add(name!)) throw Invalid("分节名称重复或无法识别。");
                TextOnlyWhitespace(section);
                var values = new List<LegacyCriteriaField>();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var value in section.Elements())
                {
                    token.ThrowIfCancellationRequested();
                    if (++fields > MaximumFields || value.Name.NamespaceName.Length != 0 ||
                        !Name(value.Name.LocalName) || !names.Add(value.Name.LocalName))
                        throw Invalid("字段名称重复、带命名空间或超过容量。");
                    var raw = value.ToString(SaveOptions.DisableFormatting);
                    var attributes = value.Attributes().ToArray();
                    var plain = value.Nodes().All(node => node is XText or XComment);
                    if (attributes.Length == 1 && attributes[0].Name == "n" && plain)
                    {
                        if (!string.IsNullOrWhiteSpace(value.Value) ||
                            !long.TryParse(attributes[0].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
                            throw Invalid("数值字段的表示无法确认。");
                        values.Add(new(value.Name.LocalName, LegacyCriteriaValueKind.Number, raw, Number: number));
                    }
                    else if (attributes.Length == 1 && attributes[0].Name == "t" && attributes[0].Value == "3" && plain)
                        values.Add(new(value.Name.LocalName, LegacyCriteriaValueKind.Text, raw, Text: value.Value));
                    else if (attributes.Length == 1 && attributes[0].Name == "t" && attributes[0].Value == "2" && plain)
                        values.Add(new(value.Name.LocalName, LegacyCriteriaValueKind.Object, raw,
                            Object: ReadObject(value.Value, depth + 1)));
                    else
                        // Binary validators and unknown typed fields remain opaque.
                        // No BinaryFormatter, reflection, scripts or external files.
                        values.Add(new(value.Name.LocalName, LegacyCriteriaValueKind.Opaque, raw));
                }
                sections.Add(new(name!, values.AsReadOnly()));
            }
            return new(sections.AsReadOnly());
        }

        private LegacyCriteriaDocument ReadObject(string text, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > MaximumObjectDepth || text.Length > MaximumExpandedBytes ||
                text.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '+' or '/' or '=' or ' ' or '\t' or '\r' or '\n')))
                throw Invalid("嵌套对象的编码或层级无法确认。");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(text); }
            catch (FormatException error) { throw Invalid("嵌套对象的 Base64 编码无效。", error); }
            if (bytes.Length == 0 || bytes.Length > MaximumExpandedBytes - expandedBytes)
                throw Invalid("嵌套对象超过累计展开容量。");
            expandedBytes += bytes.Length;
            try
            {
                var xml = new UTF8Encoding(false, true).GetString(bytes);
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                    MaxCharactersInDocument = MaximumExpandedBytes
                };
                using (var source = new StringReader(xml))
                using (var bounds = XmlReader.Create(source, settings))
                    while (bounds.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        if (bounds.Depth > 64) throw Invalid("嵌套 XML 层级超过容量。");
                    }
                using var textReader = new StringReader(xml);
                using var reader = XmlReader.Create(textReader, settings);
                return Read(XDocument.Load(reader), depth);
            }
            catch (Exception error) when (error is XmlException or DecoderFallbackException)
            { throw Invalid("嵌套对象不是有效的 UTF-8 配置 XML。", error); }
        }

        private static void TextOnlyWhitespace(XElement value)
        {
            if (value.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value)) ||
                value.Nodes().OfType<XProcessingInstruction>().Any())
                throw Invalid("配置结构含有无法解释的正文或指令。");
        }

        private static bool Name(string? value) => value is { Length: > 0 and <= 256 } &&
            !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    }

    private static ArgumentException Invalid(string reason, Exception? error = null) =>
        new("旧版条件配置不能安全解析：" + reason, error);
}
