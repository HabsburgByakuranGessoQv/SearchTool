using System.Text.Json;

namespace Search.Infrastructure.Discovery;

internal static class ReparseWorkerReplies
{
    internal static JsonElement Payload(ReadOnlySpan<byte> bytes, string session, int sequence, string state)
    {
        if (bytes.Length is < 2 or > ReparseWorkerFrames.MaximumBytes) throw ReparseWorkerFrames.Invalid();
        using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
        var root = document.RootElement;
        ReparseWorkerFrames.Shape(root, "Version", "Session", "Sequence", "State", "Payload");
        if (root.GetProperty("Version").GetInt32() != 1 || root.GetProperty("Session").GetString() != session ||
            root.GetProperty("Sequence").GetInt32() != sequence || root.GetProperty("State").GetString() != state)
            throw ReparseWorkerFrames.Invalid();
        return root.GetProperty("Payload").Clone();
    }

    internal static ReparseStoredSource Opened(JsonElement payload, string scope, string link, string relative, ReparseStoredSource? expected)
    {
        ReparseWorkerFrames.Shape(payload, "Source", "Length", "Metadata");
        var text = payload.GetProperty("Source").GetString();
        if (text is not { Length: > 0 and <= 349528 }) throw ReparseWorkerFrames.Invalid();
        var bytes = Convert.FromBase64String(text);
        if (Convert.ToBase64String(bytes) != text) throw ReparseWorkerFrames.Invalid();
        var source = ReparseStoredSourceCodec.Decode(bytes);
        if (source.ScopePath != scope || source.LinkPath != link || source.Evidence.Origin.RelativePath != relative ||
            payload.GetProperty("Length").GetInt64() != source.Evidence.Origin.Length || expected is not null && source != expected)
            throw new InvalidDataException("链接读取回执来源与当前请求不一致。");
        return source;
    }

    internal static Search.Application.LinkedContentMetadata Metadata(JsonElement payload, long length)
    {
        var value = payload.GetProperty("Metadata");
        ReparseWorkerFrames.Shape(value, "Size", "ModifiedUtc", "CreatedUtc", "AccessedUtc", "Attributes");
        var result = new Search.Application.LinkedContentMetadata(value.GetProperty("Size").GetInt64(),
            value.GetProperty("ModifiedUtc").GetDateTimeOffset(), value.GetProperty("CreatedUtc").GetDateTimeOffset(),
            value.GetProperty("AccessedUtc").GetDateTimeOffset(), (FileAttributes)value.GetProperty("Attributes").GetInt32());
        result.Validate();
        if (result.Size != length) throw ReparseWorkerFrames.Invalid();
        return result;
    }

    internal static byte[] Data(JsonElement payload, long offset, int count, long sourceLength)
    {
        if (offset < 0 || offset > sourceLength || count is < 1 or > 65536) throw new ArgumentOutOfRangeException();
        ReparseWorkerFrames.Shape(payload, "Offset", "Bytes");
        if (payload.GetProperty("Offset").GetInt64() != offset) throw ReparseWorkerFrames.Invalid();
        var text = payload.GetProperty("Bytes").GetString();
        if (text is null || text.Length > 87384) throw ReparseWorkerFrames.Invalid();
        var bytes = Convert.FromBase64String(text);
        try
        {
            if (bytes.Length != Math.Min(count, sourceLength - offset) || Convert.ToBase64String(bytes) != text)
                throw new InvalidDataException("链接读取块长度或编码与请求不一致。");
            return bytes;
        }
        catch { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); throw; }
    }
}
