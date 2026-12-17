using System.Text.Json;

namespace Search.Infrastructure.Reading;

internal static class AudioTagReadProtocol
{
    private static string? LocationPrefix(string extension) => extension.ToLowerInvariant() switch
    {
        ".mp3" => "音频元数据 / ID3",
        ".wav" => "音频元数据 / WAVE",
        ".aif" or ".aiff" => "音频元数据 / AIFF / ",
        _ => null
    };

    internal static bool IsExtension(string extension) => LocationPrefix(extension) is not null;
    internal static string? Describe(JsonElement root, string extension)
    {
        var prefix = LocationPrefix(extension);
        var declared = root.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String &&
            scope.GetString() == "audioMetadata";
        var hasUncertain = root.TryGetProperty("uncertainAudioMetadata", out var uncertain);
        if (prefix is null)
        {
            if (declared || hasUncertain) throw new InvalidDataException("音频标签来源无效。");
            return null;
        }
        if (!declared || hasUncertain && uncertain.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("音频标签范围无法确认。");
        foreach (var block in root.GetProperty("blocks").EnumerateArray())
            if (!block.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != "audioMetadata" ||
                !block.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.String ||
                !(location.GetString()?.StartsWith(prefix, StringComparison.Ordinal) ?? false))
                throw new InvalidDataException("音频标签字段来源无效。");
        var limited = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "partial";
        return "已读取可确认的音频标签；未解码音频、未识别语音，封面、二进制及其他标签变体尚未检查" +
            (limited ? "；音频或标签超过本次读取限额" : "") +
            (hasUncertain && uncertain.GetBoolean() ? "；部分字段、编码或变体无法确认，未纳入查找" : "");
    }
}

