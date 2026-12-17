using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Infrastructure.Discovery;

internal sealed record ReparseWorkerFrame
{
    public required int Version { get; init; }
    public required string Session { get; init; }
    public required int Sequence { get; init; }
    public required string Command { get; init; }
    public required JsonElement Payload { get; init; }
}

internal static class ReparseWorkerFrames
{
    internal const int MaximumBytes = 524288;
    private static readonly JsonSerializerOptions Options = new()
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false, MaxDepth = 4 };

    internal static ReparseWorkerFrame Read(Stream input)
    {
        Span<byte> prefix = stackalloc byte[4]; input.ReadExactly(prefix);
        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length is < 2 or > MaximumBytes) throw Invalid();
        var bytes = new byte[length]; input.ReadExactly(bytes);
        return Decode(bytes);
    }

    internal static ReparseWorkerFrame Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 2 or > MaximumBytes) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
            Shape(document.RootElement, "Version", "Session", "Sequence", "Command", "Payload");
            var frame = document.RootElement.Deserialize<ReparseWorkerFrame>(Options) ?? throw Invalid();
            if (frame.Version != 1 || frame.Session is not { Length: 32 } session || !session.All(char.IsAsciiHexDigit) ||
                frame.Sequence is < 0 or > 1048576 || frame.Command is not ("open" or "read" or "close" or "directory-open" or "directory-next" or "linked-directory-open")) throw Invalid();
            return frame;
        }
        catch (JsonException error) { throw new InvalidDataException("链接工作帧格式无效。", error); }
    }

    internal static void Shape(JsonElement value, params string[] required)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (property.Name.Length > 32 || names.Count >= required.Length || !names.Add(property.Name) ||
                !required.Contains(property.Name, StringComparer.Ordinal)) throw Invalid();
        if (names.Count != required.Length) throw Invalid();
    }

    internal static void Write(Stream output, string session, int sequence, string state, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, Session = session, Sequence = sequence, State = state, Payload = payload }, Options);
        try
        {
            if (bytes.Length > MaximumBytes) throw Invalid();
            Span<byte> prefix = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(prefix, bytes.Length);
            output.Write(prefix); output.Write(bytes); output.Flush();
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static InvalidDataException Invalid() => new("链接工作帧无效、超限或顺序错误。");
}
