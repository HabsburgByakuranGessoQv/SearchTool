using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BodyIndexPathMapping
{
    [JsonRequired] public string SourceRoot { get; init; } = "";
    [JsonRequired] public string TargetRoot { get; init; } = "";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BodyIndexSnapshotImport
{
    [JsonRequired] public string CommandId { get; init; } = "";
    [JsonRequired] public string IndexId { get; init; } = "";
    [JsonRequired] public string Name { get; init; } = "";
    [JsonRequired] public string SnapshotSha256 { get; init; } = "";
    [JsonRequired] public BodyIndexPathMapping[] Paths { get; init; } = [];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BodyIndexSnapshotSummary([property: JsonRequired] string SourceIndexId,
    [property: JsonRequired] string SourceGenerationId, [property: JsonRequired] string Name,
    [property: JsonRequired] DateTimeOffset CreatedUtc, [property: JsonRequired] int Sources,
    [property: JsonRequired] int CompleteBodies, [property: JsonRequired] int NameOnly, [property: JsonRequired] int Uncovered,
    [property: JsonRequired] string[] Roots, [property: JsonRequired] long Bytes, [property: JsonRequired] string Sha256);

public static class BodyIndexSnapshotContract
{
    // Fixed envelope plus the bounded generation codec. This is an offline
    // copy, not a shared writable store or an authenticated source of truth.
    public const int MaximumBytes = 64 * 1024 * 1024 + 44;
    public const string Extension = ".flidx";

    public static BodyIndexSnapshotImport ReadImport(JsonElement value)
    {
        Fields(value, ["commandId", "indexId", "name", "snapshotSha256", "paths"]);
        if (value.GetProperty("paths").ValueKind != JsonValueKind.Array) throw Invalid();
        foreach (var mapping in value.GetProperty("paths").EnumerateArray())
            Fields(mapping, ["sourceRoot", "targetRoot"]);
        return Copy(value.Deserialize<BodyIndexSnapshotImport>(Protocol.Json) ?? throw Invalid());
    }

    public static BodyIndexSnapshotImport Copy(BodyIndexSnapshotImport value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!BodyIndexDefinitionContract.Id(value.CommandId) || !BodyIndexDefinitionContract.Id(value.IndexId) ||
            string.IsNullOrWhiteSpace(value.Name) || value.Name.Length > 128 || value.Name.Any(char.IsControl) ||
            !PreviewLayoutContract.WellFormed(value.Name) || !Hash(value.SnapshotSha256) ||
            value.Paths is not { Length: >= 1 and <= ScanPathTextContract.MaximumRoots }) throw Invalid();
        var paths = value.Paths.Select(mapping => mapping is null ? throw Invalid() :
            new BodyIndexPathMapping { SourceRoot = CanonicalPath(mapping.SourceRoot), TargetRoot = CanonicalPath(mapping.TargetRoot) }).ToArray();
        if (paths.Select(mapping => mapping.SourceRoot).Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length ||
            paths.Select(mapping => mapping.TargetRoot).Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
            throw Invalid();
        if (paths.Sum(mapping => (long)mapping.SourceRoot.Length + mapping.TargetRoot.Length) > BodyIndexDefinitionContract.MaximumPathCharacters)
            throw Invalid();
        return value with { Paths = paths };
    }

    public static void ValidateSummary(BodyIndexSnapshotSummary value)
    {
        if (value is null || !BodyIndexDefinitionContract.Id(value.SourceIndexId) ||
            !BodyIndexDefinitionContract.Id(value.SourceGenerationId) || string.IsNullOrWhiteSpace(value.Name) ||
            value.Name.Length > 128 || value.Name.Any(char.IsControl) || !PreviewLayoutContract.WellFormed(value.Name) ||
            value.CreatedUtc.Offset != TimeSpan.Zero || value.CreatedUtc == DateTimeOffset.MinValue ||
            value.Sources is < 0 or > 100000 || value.CompleteBodies < 0 || value.NameOnly < 0 || value.Uncovered < 0 ||
            (long)value.CompleteBodies + value.NameOnly + value.Uncovered != value.Sources ||
            value.Roots is not { Length: >= 1 and <= ScanPathTextContract.MaximumRoots } || value.Bytes is < 45 or > MaximumBytes || !Hash(value.Sha256))
            throw Invalid();
        foreach (var root in value.Roots) _ = CanonicalPath(root);
        if (value.Roots.Sum(root => (long)root.Length) > BodyIndexDefinitionContract.MaximumPathCharacters ||
            value.Roots.Select(CanonicalPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != value.Roots.Length) throw Invalid();
    }

    // Pure spelling validation. Never probes these paths while inspecting an
    // imported file. Actual reads still use the existing local reader boundary.
    public static string CanonicalPath(string path)
    {
        BodyIndexDefinitionContract.PathText(path);
        var normalized = path.Replace('/', '\\');
        var rest = normalized[3..].TrimEnd('\\');
        if (rest.Length == 0 && normalized.Length != 3) throw Invalid();
        foreach (var part in rest.Split('\\'))
        {
            if (part.Length == 0 && rest.Length == 0) continue;
            if (part.Length == 0 || part is "." or ".." || part != part.TrimEnd(' ', '.')) throw Invalid();
            var stem = part.Split('.')[0].ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
                stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                stem[3] is >= '1' and <= '9') throw Invalid();
        }
        return normalized.Length == 3 ? normalized : normalized.TrimEnd('\\');
    }

    private static bool Hash(string value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static void Fields(JsonElement value, string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!expected.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name)) throw Invalid();
        if (seen.Count != expected.Length) throw Invalid();
    }
    private static ArgumentException Invalid() => new("索引快照请求或路径映射无效。");
}

