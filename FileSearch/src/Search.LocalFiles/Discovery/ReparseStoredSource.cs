using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Infrastructure.Discovery;

internal sealed record ReparseStoredSource(string ScopePath, string LinkPath, ReparseFileEvidence Evidence);

/// <summary>Saved source description, not an execution request or authorization.</summary>
internal static class ReparseStoredSourceCodec
{
    private sealed record Envelope
    {
        public required int Version { get; init; }
        public required string ScopePath { get; init; }
        public required string LinkPath { get; init; }
        public required string Evidence { get; init; }
    }
    private const int MaximumBytes = 262144;
    private static readonly JsonSerializerOptions Options = new()
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false, MaxDepth = 2 };

    internal static byte[] Encode(ReparseStoredSource source)
    {
        Validate(source);
        var result = JsonSerializer.SerializeToUtf8Bytes(new Envelope { Version = 1, ScopePath = source.ScopePath,
            LinkPath = source.LinkPath, Evidence = Convert.ToBase64String(ReparseEvidenceCodec.Encode(source.Evidence)) }, Options);
        if (result.Length > MaximumBytes) throw Invalid();
        return result;
    }

    internal static ReparseStoredSource Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaximumBytes) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 2 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Invalid();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
                if (property.Name.Length > 16 || names.Count >= 4 || !names.Add(property.Name)) throw Invalid();
            var envelope = root.Deserialize<Envelope>(Options) ?? throw Invalid();
            if (envelope.Version != 1 || envelope.Evidence is not { Length: > 0 and <= 87384 }) throw Invalid();
            var evidenceBytes = Convert.FromBase64String(envelope.Evidence);
            if (Convert.ToBase64String(evidenceBytes) != envelope.Evidence) throw Invalid();
            var source = new ReparseStoredSource(envelope.ScopePath, envelope.LinkPath, ReparseEvidenceCodec.Decode(evidenceBytes));
            Validate(source); return source;
        }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException)
        { throw new InvalidDataException("保存的链接来源格式无效，未读取路径。", error); }
    }

    internal static void Validate(ReparseStoredSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _ = ReparseSourceSpelling.Components(source.ScopePath, allowRoot: true);
        _ = ReparseSourceSpelling.Components(source.LinkPath);
        if (!ReparseSourceSpelling.IsDescendant(source.ScopePath, source.LinkPath)) throw Invalid();
        ReparseEvidenceCodec.Validate(source.Evidence);
    }

    internal static void ValidateCurrentScope(ReparseStoredSource source, string currentlyAuthorizedScope)
    {
        Validate(source);
        _ = ReparseSourceSpelling.Components(currentlyAuthorizedScope, allowRoot: true);
        if (!string.Equals(currentlyAuthorizedScope, source.ScopePath, StringComparison.Ordinal)) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("保存的链接来源或当前范围不一致；历史路径不能授予读取权限。");
}
