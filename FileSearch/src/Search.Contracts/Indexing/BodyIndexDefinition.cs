using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BodyIndexScope
{
    [JsonRequired] public string[] Roots { get; init; } = [];
    [JsonRequired] public string[] ExcludedRoots { get; init; } = [];
    [JsonRequired] public string[] Extensions { get; init; } = [];
    [JsonRequired] public bool IncludeSubfolders { get; init; } = true;
    [JsonRequired] public bool IncludeFileNames { get; init; } = true;
    [JsonRequired] public bool IndexContents { get; init; } = true;
    [JsonRequired] public bool SearchArchives { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool ExpandCompoundTar { get; init; }
    [JsonRequired] public bool SearchMailAttachments { get; init; }
    [JsonRequired] public TextFileEncoding TextEncoding { get; init; }
    [JsonRequired] public TextLineEndingMode TextLineEndings { get; init; }
    [JsonRequired] public bool ReadUnknownAsText { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BodyIndexDefinition
{
    [JsonRequired] public int Format { get; init; } = 1;
    [JsonRequired] public string Id { get; init; } = "";
    [JsonRequired] public string Name { get; init; } = "";
    [JsonRequired] public BodyIndexScope Scope { get; init; } = new();
}

public static class BodyIndexDefinitionContract
{
    public const int MaximumBytes = 512 * 1024;
    public const int MaximumPathCharacters = 65536;
    private static readonly string[] DefinitionFields = ["format", "id", "name", "scope"];
    private static readonly string[] ScopeFields = ["roots", "excludedRoots", "extensions", "includeSubfolders",
        "includeFileNames", "indexContents", "searchArchives", "searchMailAttachments", "textEncoding", "textLineEndings", "readUnknownAsText"];

    public static BodyIndexDefinition Read(JsonElement value)
    {
        Fields(value, DefinitionFields);
        var format = value.GetProperty("format");
        if (format.ValueKind != JsonValueKind.Number || !format.TryGetInt32(out var version) || version is not (1 or 2 or 3 or 4)) throw Invalid();
        Fields(value.GetProperty("scope"), version is 2 or 4 ? [.. ScopeFields, "expandCompoundTar"] : ScopeFields);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > MaximumBytes) throw Invalid();
        return Copy(value.Deserialize<BodyIndexDefinition>(Protocol.Json) ?? throw Invalid());
    }

    public static BodyIndexDefinition Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaximumBytes) throw Invalid();
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        return Read(json.RootElement);
    }

    public static BodyIndexDefinition Copy(BodyIndexDefinition value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Format is not (1 or 2 or 3 or 4) || value.Scope is null || value.Scope.Roots is null ||
            value.Format != RequiredFormat(value.Scope) ||
            !Id(value.Id) || string.IsNullOrWhiteSpace(value.Name) || value.Name.Length > 128 ||
            !PreviewLayoutContract.WellFormed(value.Name) || value.Name.Any(char.IsControl)) throw Invalid();
        return value with { Scope = CopyScope(value.Scope) };
    }

    public static BodyIndexScope CopyScope(BodyIndexScope value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Roots is null || value.Roots.Length is < 1 or > ScanPathTextContract.MaximumRoots || value.ExcludedRoots is null ||
            value.ExcludedRoots.Length > 256 || value.Extensions is null || value.Extensions.Length > 128 ||
            !Enum.IsDefined(value.TextEncoding) || !Enum.IsDefined(value.TextLineEndings) || !value.IncludeFileNames && !value.IndexContents ||
            value.ExpandCompoundTar && !value.SearchArchives) throw Invalid();
        var roots = value.Roots.ToArray(); var excluded = value.ExcludedRoots.ToArray(); var extensions = value.Extensions.ToArray();
        long characters = 0;
        foreach (var paths in new[] { roots, excluded })
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in paths)
            {
                PathText(path);
                if (!seen.Add(path)) throw Invalid();
                characters += path.Length;
                if (characters > MaximumPathCharacters) throw Invalid();
            }
        }
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var extension in extensions)
        {
            if (extension is null || extension.Length > 64 || !PreviewLayoutContract.WellFormed(extension) ||
                extension.Any(char.IsControl) || extension.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
                extension.Length > 0 && (extension.Length < 2 || extension[0] != '.' || extension.AsSpan(1).Contains('.')) ||
                !types.Add(extension)) throw Invalid();
        }
        return value with { Roots = roots, ExcludedRoots = excluded, Extensions = extensions };
    }

    public static int RequiredFormat(BodyIndexScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(scope.Roots);
        return scope.Roots.Length > ScanPathTextContract.LegacyMaximumRoots
            ? scope.ExpandCompoundTar ? 4 : 3
            : scope.ExpandCompoundTar ? 2 : 1;
    }

    // Labels and catalog identifiers do not alter indexed content. Exact path
    // spelling remains significant; no filesystem casing/alias guesses here.
    public static string Fingerprint(BodyIndexScope scope)
    {
        var value = CopyScope(scope);
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject(); writer.WriteNumber("indexScopeFormat", 1);
            Array("roots", value.Roots); Array("excludedRoots", value.ExcludedRoots); Array("extensions", value.Extensions);
            writer.WriteBoolean("includeSubfolders", value.IncludeSubfolders);
            writer.WriteBoolean("includeFileNames", value.IncludeFileNames);
            writer.WriteBoolean("indexContents", value.IndexContents);
            writer.WriteBoolean("searchArchives", value.SearchArchives);
            if (value.ExpandCompoundTar) writer.WriteBoolean("expandCompoundTar", true);
            writer.WriteBoolean("searchMailAttachments", value.SearchMailAttachments);
            writer.WriteNumber("textEncoding", (int)value.TextEncoding);
            writer.WriteNumber("textLineEndings", (int)value.TextLineEndings);
            writer.WriteBoolean("readUnknownAsText", value.ReadUnknownAsText); writer.WriteEndObject();
            void Array(string name, string[] values)
            {
                writer.WriteStartArray(name);
                foreach (var item in values.Order(StringComparer.Ordinal)) writer.WriteStringValue(item);
                writer.WriteEndArray();
            }
        }
        return Convert.ToHexString(SHA256.HashData(output.GetBuffer().AsSpan(0, checked((int)output.Length))));
    }

    public static bool Id(string value) =>
        value is { Length: 32 } && Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty && id.ToString("N") == value;

    public static void PathText(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length is < 3 or > 32767 || !char.IsAsciiLetter(value[0]) ||
            value[1] != ':' || value[2] is not ('\\' or '/') || value.AsSpan(2).Contains(':') ||
            value.Any(char.IsControl) || value.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0 || !PreviewLayoutContract.WellFormed(value)) throw Invalid();
        // This checks spelling only. Drive mapping, reparse points, existence
        // and stable physical identity are always checked at actual I/O time.
    }

    private static void Fields(JsonElement value, string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!expected.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name)) throw Invalid();
        if (seen.Count != expected.Length) throw Invalid();
    }
    private static ArgumentException Invalid() => new("本机索引定义无效或超过限制。");
}

