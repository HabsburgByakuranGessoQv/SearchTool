using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Infrastructure.Discovery;

/// <summary>Bounded transport bytes only. Decoding never acquires authority or touches a path.</summary>
internal static class ReparseEvidenceCodec
{
    private const int MaximumBytes = 65536;
    private sealed record Envelope
    {
        public required int Version { get; init; }
        public required ReparseFileEvidence Evidence { get; init; }
    }
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 8
    };

    internal static byte[] Encode(ReparseFileEvidence evidence)
    {
        Validate(evidence);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope { Version = 1, Evidence = evidence }, Options);
        if (bytes.Length > MaximumBytes) throw Invalid();
        return bytes;
    }

    internal static ReparseFileEvidence Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaximumBytes) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
            Unique(document.RootElement);
            Shape(document.RootElement);
            var envelope = document.RootElement.Deserialize<Envelope>(Options) ?? throw Invalid();
            if (envelope.Version != 1) throw Invalid();
            Validate(envelope.Evidence);
            return envelope.Evidence;
        }
        catch (JsonException error) { throw new InvalidDataException("链接来源证据格式无效。", error); }
    }

    private static void Shape(JsonElement root)
    {
        Require(root, "Version", "Evidence");
        var evidence = root.GetProperty("Evidence"); Require(evidence, "Origin", "Sha256");
        var origin = evidence.GetProperty("Origin"); Require(origin, "Scope", "Link", "Directory", "File", "Length", "RelativePath");
        foreach (var name in new[] { "Scope", "Link", "Directory", "File" })
            Require(origin.GetProperty(name), "Volume", "Low", "High");
    }

    private static void Require(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != names.Length ||
            names.Any(name => !value.TryGetProperty(name, out _))) throw Invalid();
    }

    internal static void Validate(ReparseFileEvidence evidence)
    {
        if (evidence?.Origin is not { } origin || !origin.Scope.Valid || !origin.Link.Valid ||
            !origin.Directory.Valid || !origin.File.Valid || origin.Length is < 0 or > 1024L * 1024 * 1024 ||
            evidence.Sha256 is not { Length: 64 } hash || hash.Any(character => !char.IsAsciiHexDigit(character))) throw Invalid();
        if (origin.Scope.Volume != origin.Link.Volume || origin.Scope.Volume != origin.Directory.Volume ||
            origin.Scope.Volume != origin.File.Volume) throw Invalid();
        _ = ReparseTargetScope.AuthorizedDirectory.DescendantPath(@"C:\scope", origin.RelativePath);
    }

    private static void Unique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (names.Count >= 8 || property.Name.Length > 32 || !names.Add(property.Name)) throw Invalid();
                Unique(property.Value);
            }
        }
        else if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("链接来源证据无效或版本不受支持；未读取来源。");
}
