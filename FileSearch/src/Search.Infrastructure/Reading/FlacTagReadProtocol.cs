using System.Text.Json;

namespace Search.Infrastructure.Reading;

internal static class FlacTagReadProtocol
{
    internal static bool IsExtension(string extension) => extension.Equals(".flac", StringComparison.OrdinalIgnoreCase);
    internal static string? Describe(JsonElement root, string extension)
    {
        var audio = IsExtension(extension);
        var declared = root.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String &&
            scope.GetString() == "flacMetadata";
        var hasUncertain = root.TryGetProperty("uncertainFlacMetadata", out var uncertain);
        if (!audio)
        {
            if (declared || hasUncertain) throw new InvalidDataException("音频标签来源无效。");
            return null;
        }
        if (!declared || hasUncertain && uncertain.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("音频标签范围无法确认。");
        foreach (var block in root.GetProperty("blocks").EnumerateArray())
            if (!block.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != "flacMetadata" ||
                !block.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.String ||
                !(location.GetString()?.StartsWith("音频元数据 / FLAC / ", StringComparison.Ordinal) ?? false))
                throw new InvalidDataException("音频标签字段来源无效。");
        var limited = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "partial";
        return "已读取可确认的FLAC流参数和评论标签；未解码音频或验证音频MD5，语音、封面及二进制资源尚未检查" +
            (limited ? "；音频或标签超过本次读取限额" : "") +
            (hasUncertain && uncertain.GetBoolean() ? "；部分字段、编码或变体无法确认，未纳入查找" : "");
    }
}

