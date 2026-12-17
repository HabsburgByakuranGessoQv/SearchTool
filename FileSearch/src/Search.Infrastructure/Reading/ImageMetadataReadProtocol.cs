using System.Text.Json;

namespace Search.Infrastructure.Reading;

// Image metadata is deliberately separate from pixel text and from spreadsheet count alternatives.
internal static class ImageMetadataReadProtocol
{
    internal static bool IsExtension(string extension) => extension.ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".tif" or ".tiff" or ".gif" or ".bmp";
    internal static string? Describe(JsonElement root, string extension)
    {
        var image = IsExtension(extension);
        var declared = root.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String &&
            scope.GetString() is "imageMetadata" or "imageMetadata+xmpFields";
        var hasUncertain = root.TryGetProperty("uncertainImageMetadata", out var uncertain);
        if (!image)
        {
            if (declared || hasUncertain) throw new InvalidDataException("图像元数据来源无效。");
            return null;
        }
        if (!declared || hasUncertain && uncertain.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("图像元数据范围无法确认。");
        foreach (var block in root.GetProperty("blocks").EnumerateArray())
        {
            if (!block.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != "imageMetadata" ||
                !block.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.String ||
                !(location.GetString()?.StartsWith("图像元数据 / ", StringComparison.Ordinal) ?? false))
                throw new InvalidDataException("图像元数据字段来源无效。");
        }
        var limited = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "partial";
        return (scope.GetString() == "imageMetadata+xmpFields"
            ? "已读取可确认的图像元数据及XMP独立字段/数组项/结构叶值；像素文字、OCR、XMP完整语义/限定属性、二进制配置及嵌入资源尚未检查"
            : "已读取可确认的图像元数据字段；像素文字、OCR、XMP、二进制配置及嵌入资源尚未检查") +
            (limited ? "；图像或元数据超过本次读取限额" : "") +
            (hasUncertain && uncertain.GetBoolean() ? "；部分标签损坏、未知或无法确认，未纳入查找" : "");
    }
}

