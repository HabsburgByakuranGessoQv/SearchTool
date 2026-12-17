namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    private static bool SlideXmlExtension(string extension) => extension.ToLowerInvariant() is
        ".pptx" or ".pptm" or ".potx" or ".potm" or ".ppsx" or ".ppsm";

    private static bool SpreadsheetCommentExtension(string extension) =>
        extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".xlsm", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".xltx", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".xltm", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".xls", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".xlt", StringComparison.OrdinalIgnoreCase);

    private static bool OdtTextExtension(string extension) =>
        extension.Equals(".odt", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".ott", StringComparison.OrdinalIgnoreCase);

    private static bool WordXmlExtension(string extension) =>
        extension.Equals(".docx", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".docm", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".dotx", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".dotm", StringComparison.OrdinalIgnoreCase);

    private static bool LegacyWordExtension(string extension) =>
        extension.Equals(".doc", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".dot", StringComparison.OrdinalIgnoreCase);

    private static bool LegacySlideExtension(string extension) =>
        extension.Equals(".ppt", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".pot", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".pps", StringComparison.OrdinalIgnoreCase);
}

