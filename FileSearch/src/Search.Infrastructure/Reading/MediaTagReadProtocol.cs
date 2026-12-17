using System.Text.Json;

namespace Search.Infrastructure.Reading;

internal static class MediaTagReadProtocol
{
    internal static bool IsExtension(string extension) => extension.ToLowerInvariant() is ".mp4" or ".m4a" or ".3g2";
    internal static string? Describe(JsonElement root, string extension)
    {
        var media = IsExtension(extension);
        var declared = root.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String &&
            scope.GetString() == "mediaMetadata";
        var hasUncertain = root.TryGetProperty("uncertainMediaMetadata", out var uncertain);
        if (!media)
        {
            if (declared || hasUncertain) throw new InvalidDataException("媒体标签来源无效。");
            return null;
        }
        if (!declared || hasUncertain && uncertain.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("媒体标签范围无法确认。");
        foreach (var block in root.GetProperty("blocks").EnumerateArray())
            if (!block.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != "mediaMetadata" ||
                !block.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.String ||
                !(location.GetString()?.StartsWith("媒体元数据 / ISO BMFF / ", StringComparison.Ordinal) ?? false))
                throw new InvalidDataException("媒体标签字段来源无效。");
        var limited = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "partial";
        return "已读取可确认的媒体标签；未解码画面或音频，字幕、语音、封面、二进制及其他标签变体尚未检查" +
            (limited ? "；媒体或标签超过本次读取限额" : "") +
            (hasUncertain && uncertain.GetBoolean() ? "；部分字段、编码或变体无法确认，未纳入查找" : "");
    }
}

