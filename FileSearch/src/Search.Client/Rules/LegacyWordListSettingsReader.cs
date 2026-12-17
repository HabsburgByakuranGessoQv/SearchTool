using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using Microsoft.Win32.SafeHandles;
using Search.Contracts;

namespace Search.Client;

internal sealed record LegacyWordListSettings(int? Profile, int? NearGap, int? LineLength, bool? NormalizeQuotes);

internal static class LegacyWordListSettingsReader
{
    internal static LegacyWordListSettings ReadFile(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var input = OpenFile(path);
        var settings = Read(input);
        cancellationToken.ThrowIfCancellationRequested();
        return settings;
    }

    internal static FileStream OpenFile(string path)
    {
        path = LocalPath.ValidateSource(path);
        const uint flags = 0x00100000 | 0x00200000 | 0x40000000 | 0x08000000;
        SafeFileHandle? handle = CreateFileW(@"\\?\" + path, 0x80000000, 1, 0, 3, flags, 0);
        try
        {
            if (handle.IsInvalid) throw new IOException("无法读取设置文件。", new Win32Exception(Marshal.GetLastPInvokeError()));
            if (GetFileType(handle) != 1) throw new IOException("请选择本机普通设置文件。");
            ValidateAttributes(File.GetAttributes(handle));
            LocalPath.ValidateSource(path);
            var stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: true);
            handle = null;
            return stream;
        }
        finally { handle?.Dispose(); }
    }

    internal static void ValidateAttributes(FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device |
            FileAttributes.Offline | (FileAttributes)0x00400000)) != 0)
            throw new IOException("请选择本机可读取的普通设置文件。");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);

    internal static LegacyWordListSettings Read(Stream input)
    {
        using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null, MaxCharactersInDocument = 1024 * 1024, CloseInput = false });
        var rootMatches = false;
        var optionsSection = false;
        var count = 0;
        string? setting = null;
        var gapCount = 0;
        string? gapSetting = null;
        var lineCount = 0;
        string? lineSetting = null;
        var quotesCount = 0;
        string? quotesSetting = null;
        var quotesListCount = 0;
        string? quotesList = null;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.Depth == 0)
                rootMatches = reader.LocalName == "cfg" && reader.NamespaceURI.Length == 0;
            else if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1)
                optionsSection = rootMatches && reader.LocalName == "section" && reader.NamespaceURI.Length == 0 &&
                    reader.GetAttribute("name") == "Options" && !reader.IsEmptyElement;
            else if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == 1)
                optionsSection = false;
            else if (reader.NodeType == XmlNodeType.Element && reader.Depth == 2 && optionsSection &&
                reader.LocalName == "LikeSimilarity" && reader.NamespaceURI.Length == 0)
            {
                count++;
                setting = reader.GetAttribute("n");
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.Depth == 2 && optionsSection &&
                reader.LocalName == "MaxNearDistance" && reader.NamespaceURI.Length == 0)
            {
                gapCount++;
                gapSetting = reader.GetAttribute("n");
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.Depth == 2 && optionsSection &&
                reader.LocalName == "MaxLineLength" && reader.NamespaceURI.Length == 0)
            {
                lineCount++;
                lineSetting = reader.GetAttribute("n");
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.Depth == 2 && optionsSection &&
                reader.LocalName == "NormalizeQuotes" && reader.NamespaceURI.Length == 0)
            {
                quotesCount++;
                quotesSetting = reader.GetAttribute("n");
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.Depth == 2 && optionsSection &&
                reader.LocalName == "NormalizeQuotesList" && reader.NamespaceURI.Length == 0)
            {
                quotesListCount++;
                using var subtree = reader.ReadSubtree();
                var characters = new StringBuilder();
                var plain = true;
                while (subtree.Read())
                {
                    if (subtree.Depth > 0 && subtree.NodeType == XmlNodeType.Element) plain = false;
                    if (subtree.Depth == 1 && subtree.NodeType is (XmlNodeType.Text or XmlNodeType.CDATA or
                        XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace))
                    {
                        if (characters.Length + subtree.Value.Length > 64) plain = false;
                        else characters.Append(subtree.Value);
                    }
                }
                quotesList = plain ? characters.ToString() : null;
            }
        }
        int? profile = count == 1 && int.TryParse(setting, NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out var parsedProfile) && parsedProfile is >= 0 and <= 2 ? parsedProfile : null;
        int? nearGap = gapCount == 1 && int.TryParse(gapSetting, NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out var parsedGap) && NearConditionContract.IsValidGap(parsedGap) ? parsedGap : null;
        int? lineLength = lineCount == 1 && int.TryParse(lineSetting, NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out var parsedLength) &&
            parsedLength is LegacyWordPatternContract.ShortLineLength or LegacyWordPatternContract.LongLineLength ? parsedLength : null;
        int? quotesValue = quotesCount == 1 && int.TryParse(quotesSetting, NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out var parsedQuotes) ? parsedQuotes : null;
        bool? normalizeQuotes = quotesValue switch
        {
            0 => false,
            1 when quotesListCount == 1 && quotesList is { Length: > 0 and <= 64 } &&
                quotesList.ToHashSet().SetEquals(ReferenceWordListContract.SupportedStyledQuotes) => true,
            _ => null
        };
        if (profile is null && nearGap is null && lineLength is null && normalizeQuotes is null)
        {
            if (count == 1 && int.TryParse(setting, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var unsupported) &&
                unsupported is < 0 or > 2)
                throw new InvalidDataException("此相似设置暂不支持，请保留原词表。");
            throw new InvalidDataException("未找到可确认的相似设置。");
        }
        return new(profile, nearGap, lineLength, normalizeQuotes);
    }

}
