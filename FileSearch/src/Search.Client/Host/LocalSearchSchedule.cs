using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Contracts;

namespace Search.Client;

// Passive application-owned definition. No Windows Task Scheduler registration,
// background service, password or process-start authority is represented here.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LocalSearchSchedule
{
    [JsonRequired] public int Version { get; init; } = 1;
    [JsonRequired] public string Id { get; init; } = "";
    [JsonRequired] public string Name { get; init; } = "";
    [JsonRequired] public bool Enabled { get; init; }
    [JsonRequired] public DateTimeOffset FirstUtc { get; init; }
    [JsonRequired] public int? EveryDays { get; init; }
    [JsonRequired] public string ConditionsBase64 { get; init; } = "";
    [JsonRequired] public string ConditionsSha256 { get; init; } = "";
}

public static class LocalSearchScheduleContract
{
    public const int MaximumBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(Protocol.Json) { PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, NumberHandling = JsonNumberHandling.Strict };
    public static LocalSearchSchedule Copy(LocalSearchSchedule value)
    {
        if (value is null || value.Version != 1 || !Guid.TryParseExact(value.Id, "N", out var id) || id == Guid.Empty || id.ToString("N") != value.Id ||
            value.Name is not { Length: >= 1 and <= 80 } || string.IsNullOrWhiteSpace(value.Name) || value.Name.Any(char.IsControl) ||
            !PreviewLayoutContract.WellFormed(value.Name) || value.FirstUtc.UtcDateTime.Year is < 2020 or > 9990 ||
            value.FirstUtc.Ticks % TimeSpan.TicksPerSecond != 0 || value.EveryDays is < 1 or > 365) throw Invalid();
        _ = Conditions(value);
        return value with { FirstUtc = value.FirstUtc.ToUniversalTime() };
    }
    public static byte[] Conditions(LocalSearchSchedule value)
    {
        if (value is null || value.ConditionsBase64 is not { Length: > 0 } || value.ConditionsBase64.Length > (SavedScanConditionsContract.MaximumBytes + 2) / 3 * 4 ||
            value.ConditionsSha256 is not { Length: 64 } || value.ConditionsSha256.Any(c => !char.IsAsciiHexDigit(c) || char.IsUpper(c))) throw Invalid();
        byte[] bytes;
        try { bytes = Convert.FromBase64String(value.ConditionsBase64); } catch (FormatException error) { throw new ArgumentException("计划条件字节无效。", error); }
        if (bytes.Length is < 1 or > SavedScanConditionsContract.MaximumBytes || Convert.ToBase64String(bytes) != value.ConditionsBase64 ||
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() != value.ConditionsSha256) throw Invalid();
        return bytes;
    }
    public static byte[] Encode(LocalSearchSchedule value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Copy(value), Json);
        if (bytes.Length > MaximumBytes) throw Invalid(); return bytes;
    }
    public static LocalSearchSchedule Decode(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 2 or > MaximumBytes) throw Invalid();
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 3 });
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in document.RootElement.EnumerateObject()) if (!names.Add(field.Name)) throw Invalid();
        if (!document.RootElement.TryGetProperty("firstUtc", out var instant) || instant.ValueKind != JsonValueKind.String ||
            !DateTimeOffset.TryParseExact(instant.GetString(), ["yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss'Z'"],
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out _)) throw Invalid();
        return Copy(document.RootElement.Deserialize<LocalSearchSchedule>(Json) ?? throw Invalid());
    }
    public static string Fingerprint(LocalSearchSchedule value) => Convert.ToHexString(SHA256.HashData(Encode(value))).ToLowerInvariant();
    private static ArgumentException Invalid() => new("应用内计划定义无效；须保留明确时间、固定条件字节及摘要，不支持后台托管。");
}
