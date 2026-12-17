using System.Text.Json;

namespace Search.Infrastructure.Reading;

internal static class OggTagReadProtocol
{
    private const string OpusLocation = "音频元数据 / OGG Opus / ";
    private const string SpeexLocation = "音频元数据 / OGG Speex / ";
    private const string VorbisLocation = "音频元数据 / OGG Vorbis / ";

    internal static bool IsExtension(string extension) => extension.ToLowerInvariant() is ".ogg" or ".opus" or ".spx";
    internal static string? Describe(JsonElement root, string extension)
    {
        var audio = IsExtension(extension);
        var declared = root.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String &&
            scope.GetString() == "oggMetadata";
        var hasUncertain = root.TryGetProperty("uncertainOggMetadata", out var uncertain);
        if (!audio)
        {
            if (declared || hasUncertain) throw new InvalidDataException("音频标签来源无效。");
            return null;
        }
        if (!declared || hasUncertain && uncertain.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("音频标签范围无法确认。");
        var opus = extension.Equals(".opus", StringComparison.OrdinalIgnoreCase);
        var speex = extension.Equals(".spx", StringComparison.OrdinalIgnoreCase);
        var prefix = opus ? OpusLocation : speex ? SpeexLocation : null;
        foreach (var block in root.GetProperty("blocks").EnumerateArray())
            if (!block.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != "oggMetadata" ||
                !block.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.String ||
                location.GetString() is not string label || !MatchesLocation(label, prefix))
                throw new InvalidDataException("音频标签字段来源无效。");
        var limited = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "partial";
        var codecs = opus ? "Opus" : speex ? "Speex" : "Vorbis/Opus/Speex";
        return $"已读取单流OGG {codecs}可确认的识别参数和评论；页校验不等于音频已解码，语音、封面、音频包及其他映射尚未检查" +
            (limited ? "；音频或标签超过本次读取限额" : "") +
            (hasUncertain && uncertain.GetBoolean() ? "；部分字段、编码或变体无法确认，未纳入查找" : "");
    }

    private static bool MatchesLocation(string label, string? prefix) => prefix is not null
        ? label.StartsWith(prefix, StringComparison.Ordinal)
        : label.StartsWith(VorbisLocation, StringComparison.Ordinal) ||
            label.StartsWith(OpusLocation, StringComparison.Ordinal) ||
            label.StartsWith(SpeexLocation, StringComparison.Ordinal);
}

