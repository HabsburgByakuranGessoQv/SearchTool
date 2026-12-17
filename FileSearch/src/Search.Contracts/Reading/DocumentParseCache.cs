using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DocumentParseCacheState(
    [property: JsonRequired] bool Enabled,
    [property: JsonRequired] bool ConfiguredEnabled,
    [property: JsonRequired] bool? PersistedEnabled,
    [property: JsonRequired] bool Available,
    [property: JsonRequired] int? Entries,
    [property: JsonRequired] long? RetainedBytes,
    [property: JsonRequired] long CapacityBytes,
    [property: JsonRequired] long? Hits,
    [property: JsonRequired] long? Misses,
    [property: JsonRequired] string? Notice)
{
    public DocumentParsePersistenceView? Persistence { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DocumentParsePersistenceView(
    [property: JsonRequired] bool Enabled,
    [property: JsonRequired] bool ConfiguredEnabled,
    [property: JsonRequired] bool? PersistedEnabled,
    [property: JsonRequired] bool Available,
    [property: JsonRequired] int? Entries,
    [property: JsonRequired] long? StoredBytes,
    [property: JsonRequired] long CapacityBytes,
    [property: JsonRequired] string? Notice);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DocumentParseCacheApply([property: JsonRequired] bool Enabled);

public static class DocumentParseCacheContract
{
    public const string PreferenceName = "documentParseCacheEnabled";
    public const string PersistencePreferenceName = "documentParseCachePersistent";
    public const long DefaultDiskBytes = 64L * 1024 * 1024;
    public const long MaximumDiskBytes = 256L * 1024 * 1024;
    public const long MaximumBytes = 64L * 1024 * 1024;
    public const int MaximumEntries = 32;
    public const int MaximumPreferenceBytes = 4096;

    // One shared field contract; unrelated desktop preferences remain owned by
    // their modules. An absent field in an older valid file keeps the default.
    public static bool ReadPreference(JsonElement value) => ReadField(value, PreferenceName, fallback: true);
    public static bool ReadPersistencePreference(JsonElement value) => ReadField(value, PersistencePreferenceName, fallback: false);

    private static bool ReadField(JsonElement value, string name, bool fallback)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var found = false; var enabled = fallback;
        foreach (var property in value.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (found || property.Name != name ||
                property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid();
            found = true; enabled = property.Value.GetBoolean();
        }
        return enabled;
    }

    public static void Validate(DocumentParseCacheState state)
    {
        if (state is null || state.CapacityBytes is < 1 or > MaximumBytes ||
            state.Enabled != (state.Available && state.ConfiguredEnabled) ||
            state.Notice is { } notice && (notice.Length is 0 or > 1024 || !PreviewLayoutContract.WellFormed(notice)))
            throw Invalid();
        if (state.Available)
        {
            if (state.Entries is null or < 0 or > MaximumEntries ||
                state.RetainedBytes is null or < 0 || state.RetainedBytes > state.CapacityBytes ||
                state.Hits is null or < 0 || state.Misses is null or < 0) throw Invalid();
        }
        else if (state.Entries is not null || state.RetainedBytes is not null ||
            state.Hits is not null || state.Misses is not null) throw Invalid();
        if (state.PersistedEnabled is null && state.Notice is null) throw Invalid();
        if (state.Persistence is { } disk)
        {
            if (disk.CapacityBytes is < 1 or > MaximumDiskBytes || disk.Enabled != (disk.Available && state.Enabled && disk.ConfiguredEnabled) ||
                disk.Notice is { } problem && (problem.Length is 0 or > 1024 || !PreviewLayoutContract.WellFormed(problem)) ||
                (disk.PersistedEnabled is null || !disk.Available) && disk.Notice is null) throw Invalid();
            if (disk.Available)
            {
                if (disk.Entries is null or < 0 or > 64 || disk.StoredBytes is null or < 0 or > 2147483648L) throw Invalid();
            }
            else if (disk.Entries is not null || disk.StoredBytes is not null) throw Invalid();
        }
    }

    public static void Empty(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any()) throw Invalid();
    }

    public static DocumentParseCacheApply ReadApply(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var properties = value.EnumerateObject().ToArray();
        if (properties.Length != 1 || properties[0].Name != "enabled" ||
            properties[0].Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid();
        return new(properties[0].Value.GetBoolean());
    }

    private static ArgumentException Invalid() => new("文档解析缓存设置或状态无法确认。");
}
