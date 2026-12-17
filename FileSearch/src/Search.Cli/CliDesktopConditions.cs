using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Contracts;

namespace Search.Cli;

// The CLI can use the concrete conditions captured by the desktop. Dynamic
// location definitions need desktop evaluation and are deliberately rejected.
internal static class CliDesktopConditions
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Location([property: JsonRequired] string RootsText,
        [property: JsonRequired] string ExcludedText, string[]? LiteralRoots, string[]? LiteralExcluded);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Envelope([property: JsonRequired] string Kind, [property: JsonRequired] int Format,
        [property: JsonRequired] byte[] Conditions, [property: JsonRequired] string Sha256,
        [property: JsonRequired] JsonElement DynamicLocations, [property: JsonRequired] Location Location,
        [property: JsonRequired] string LocationSha256);
    private static readonly JsonSerializerOptions Json = new(Protocol.Json)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false, MaxDepth = 32 };

    internal static (byte[] Conditions, bool DesktopLocations) Unwrap(byte[] bytes)
    {
        if (bytes.Length is 0 or > SavedScanConditionsContract.MaximumBytes) throw new ArgumentException("条件文件为空或过大。");
        ReadOnlyMemory<byte> input = bytes;
        if (input.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) input = input[3..];
        while (!input.IsEmpty && input.Span[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') input = input[1..];
        if (input.IsEmpty || input.Span[0] != (byte)'{') return (bytes, false);
        using var document = JsonDocument.Parse(input);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("kind", out var kind) ||
            kind.ValueKind != JsonValueKind.String || kind.GetString() != "file-search-desktop-conditions")
            return (bytes, false);
        RejectDuplicates(document.RootElement);
        var envelope = document.RootElement.Deserialize<Envelope>(Json) ?? throw new InvalidDataException("条件文件无效。");
        if (envelope.Format != 5 || envelope.Conditions is not { Length: > 0 } ||
            envelope.Sha256 != Convert.ToHexString(SHA256.HashData(envelope.Conditions)) || envelope.Location is null)
            throw new InvalidDataException("条件文件格式或内容无法确认。");
        ValidateLocation(envelope.Location);
        if (envelope.LocationSha256 != Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(envelope.Location, Json))))
            throw new InvalidDataException("条件中的位置无法确认。");
        var dynamic = envelope.DynamicLocations;
        if (dynamic.ValueKind != JsonValueKind.Object || dynamic.EnumerateObject().Count() != 2 ||
            !dynamic.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.False ||
            !dynamic.TryGetProperty("sources", out var sources) || sources.ValueKind != JsonValueKind.Array || sources.GetArrayLength() != 0)
            throw new ArgumentException("此条件包含动态位置，请在桌面中使用。");
        return (envelope.Conditions.ToArray(), true);
    }

    private static void ValidateLocation(Location location)
    {
        if (location.RootsText is null || location.ExcludedText is null ||
            location.RootsText.Length > 65536 || location.ExcludedText.Length > 65536 ||
            (location.LiteralRoots is null) != (location.LiteralExcluded is null))
            throw new InvalidDataException("条件中的位置无效。");
        Validate(location.RootsText, location.LiteralRoots);
        Validate(location.ExcludedText, location.LiteralExcluded);
        static void Validate(string text, string[]? marked)
        {
            if (marked is null) return;
            var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in marked)
            {
                if (string.IsNullOrWhiteSpace(path) || !lines.Contains(path) || !seen.Add(path))
                    throw new InvalidDataException("条件中的位置标记无效。");
                ScanPathTextContract.Validate(path);
            }
        }
    }

    private static void RejectDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            {
                if (!names.Add(field.Name)) throw new InvalidDataException("条件文件存在重复字段。");
                RejectDuplicates(field.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicates(item);
    }
}
