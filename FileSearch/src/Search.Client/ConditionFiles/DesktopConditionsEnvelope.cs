using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Contracts;

namespace Search.Client.ConditionFiles;

// Desktop-only envelope. Host request/history remain concrete; old condition files remain readable.
internal static class DesktopConditionsEnvelope
{
    private const string Kind = "file-search-desktop-conditions";
    private sealed record Content([property: JsonRequired] string Kind, [property: JsonRequired] int Format,
        [property: JsonRequired] byte[] Conditions, [property: JsonRequired] string Sha256,
        [property: JsonRequired] DynamicLocationDefinition DynamicLocations)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ConditionLocationSpelling? Location { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LocationSha256 { get; init; }
    }
    private static readonly JsonSerializerOptions Json = new(Protocol.Json)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false, MaxDepth = 32 };

    internal static byte[] Wrap(byte[] conditions, DynamicLocationDefinition definition,
        ConditionLocationSpelling? location = null)
    {
        var copy = DynamicLocationDefinition.Copy(definition);
        if (conditions.Length is 0 or > SavedScanConditionsContract.MaximumBytes - 3) throw new ArgumentException("条件为空或过大。");
        var spelling = location?.Copy();
        if (spelling is null && copy.IsEmpty) return conditions.ToArray();
        var result = JsonSerializer.SerializeToUtf8Bytes(new Content(Kind,
            spelling is not null ? 5 : copy.Mixed is not null ? 4 : copy.FolderMode != FolderExpressionMode.PlainText ? 3 : copy.Segmented is null ? 1 : 2, conditions,
            Convert.ToHexString(SHA256.HashData(conditions)), copy)
        { Location = spelling, LocationSha256 = spelling?.Hash() }, Json);
        if (result.Length > SavedScanConditionsContract.MaximumBytes - 3) throw new ArgumentException("条件和动态清单定义合计过大，无法保存。");
        return result;
    }

    internal static (byte[] Conditions, DynamicLocationDefinition Definition) Unwrap(byte[] bytes)
    {
        var result = UnwrapWithLocation(bytes);
        return (result.Conditions, result.Definition);
    }
    internal static (byte[] Conditions, DynamicLocationDefinition Definition, ConditionLocationSpelling? Location) UnwrapWithLocation(byte[] bytes)
    {
        if (bytes.Length is 0 or > SavedScanConditionsContract.MaximumBytes) throw new ArgumentException("条件文件为空或过大。");
        ReadOnlyMemory<byte> input = bytes;
        if (input.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) input = input[3..];
        while (!input.IsEmpty && input.Span[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') input = input[1..];
        // Preserve the existing decoder's legacy container and invalid-file diagnosis.
        if (input.IsEmpty || input.Span[0] != (byte)'{') return (bytes.ToArray(), DynamicLocationDefinition.Empty, null);
        using var document = JsonDocument.Parse(input);
        if (!document.RootElement.TryGetProperty("kind", out var kind) || kind.GetString() != Kind)
            return (bytes.ToArray(), DynamicLocationDefinition.Empty, null);
        RejectDuplicates(document.RootElement);
        var value = document.RootElement.Deserialize<Content>(Json) ?? throw new InvalidDataException("桌面条件格式无效。");
        if (value.Format is not (1 or 2 or 3 or 4 or 5) || value.DynamicLocations is null || value.Conditions is not { Length: > 0 } || value.Sha256 != Convert.ToHexString(SHA256.HashData(value.Conditions)))
            throw new InvalidDataException("桌面条件版本或内容摘要无效。");
        var hasSegmented = document.RootElement.GetProperty("dynamicLocations").TryGetProperty("segmented", out _);
        if (value.Format == 1 && hasSegmented || value.Format == 2 && value.DynamicLocations?.Segmented is null)
            throw new InvalidDataException("桌面条件版本与分段定义不一致。");
        var hasMode = document.RootElement.GetProperty("dynamicLocations").TryGetProperty("folderMode", out _);
        if (value.Format < 3 && hasMode || value.Format == 3 && (!hasMode || value.DynamicLocations.FolderMode == FolderExpressionMode.PlainText))
            throw new InvalidDataException("桌面条件版本与动态目录模式不一致。");
        var hasMixed = document.RootElement.GetProperty("dynamicLocations").TryGetProperty("mixed", out _);
        if (value.Format < 4 && hasMixed || value.Format == 4 && value.DynamicLocations.Mixed is null)
            throw new InvalidDataException("桌面条件版本与动态混合定义不一致。");
        var hasLocation = document.RootElement.TryGetProperty("location", out _);
        var hasLocationHash = document.RootElement.TryGetProperty("locationSha256", out _);
        if (value.Format < 5 && (hasLocation || hasLocationHash) ||
            value.Format == 5 && (value.Location is null || value.LocationSha256 is null))
            throw new InvalidDataException("条件的位置原文不完整。");
        var location = value.Location?.Copy();
        if (location is not null && value.LocationSha256 != location.Hash())
            throw new InvalidDataException("条件的位置原文无法确认。");
        return (value.Conditions.ToArray(), DynamicLocationDefinition.Copy(value.DynamicLocations), location);
    }

    private static void RejectDuplicates(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in node.EnumerateObject())
            { if (!names.Add(property.Name)) throw new InvalidDataException("条件文件存在重复字段。"); RejectDuplicates(property.Value); }
        }
        else if (node.ValueKind == JsonValueKind.Array) foreach (var child in node.EnumerateArray()) RejectDuplicates(child);
    }
}

