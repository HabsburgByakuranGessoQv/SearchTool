using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Contracts;

namespace Search.Application;

public sealed record RestoredReferenceFileLists(string Expression, bool Wildcards, ReferenceFileListExpansionResult Expansion);

/// <summary>Read-free source evidence encoding. This is not an ordinary conditions or rules package.</summary>
public static class ReferenceFileListSnapshot
{
    public const int MaximumBytes = ReferenceFileListSourceContract.MaximumSnapshotBytes;
    private const string LegacyFormat = "filesearch.reference-filelists/v1";
    private const string ExactFormat = "filesearch.reference-filelists/v2";
    private const string LegacyOptionsFormat = "filesearch.reference-filelists/v4";
    private const string LegacyPathOptionsFormat = "filesearch.reference-filelists/v5";
    private const string ExactOuterFormat = "filesearch.reference-filelists/v6";
    private const string LegacyOuterFormat = "filesearch.reference-filelists/v7";
    private static readonly JsonSerializerOptions Json = new(Protocol.Json)
    {
        MaxDepth = 8, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false, DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.Strict
    };

    public static byte[] Encode(string expression, bool wildcards, ReferenceFileListExpansionResult expansion, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(expansion);
        var rebuilt = ReferenceFileListExpansion.Expand(expression, wildcards, expansion.Sources, expansion.ExactPaths, expansion.OuterOptions, cancellationToken);
        if (expansion.Condition is null || !JsonSerializer.SerializeToUtf8Bytes(rebuilt.Condition, Protocol.Json).AsSpan().SequenceEqual(
            JsonSerializer.SerializeToUtf8Bytes(RuleTemplates.Copy(expansion.Condition), Protocol.Json)))
            throw Invalid();
        var sources = rebuilt.Sources.Select(input => new Source(input.Reference.Path, input.Reference.Encoding,
            input.Reference.PreviewSha256, input.Conversion.Source.Encoding, input.Conversion.Source.Sha256,
            input.Conversion.Source.Modified, input.Conversion.Source.LoadedAt, input.Conversion.Source.ChangedSincePreview,
            input.Conversion.OriginalBytes!, input.Wildcards, input.RequireAll, input.NormalizeQuotes)
            { LegacyLineLength = input.LegacyLineLength, LegacyDefaultNearGap = input.LegacyDefaultNearGap,
                LegacyLikeProfile = input.LegacyLikeProfile }).ToArray();
        var hasOptions = sources.Any(source => source.LegacyLineLength is not null || source.LegacyDefaultNearGap is not null || source.LegacyLikeProfile is not null);
        var format = expansion.OuterOptions is not null ? expansion.ExactPaths ? ExactOuterFormat : LegacyOuterFormat :
            hasOptions ? expansion.ExactPaths ? LegacyOptionsFormat : LegacyPathOptionsFormat : expansion.ExactPaths ? ExactFormat : LegacyFormat;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(format, expression, wildcards, sources)
            { OuterOptions = expansion.OuterOptions }, Json);
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes.Length > MaximumBytes) throw Invalid();
        return bytes;
    }

    public static RestoredReferenceFileLists Decode(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes.Length is < 1 or > MaximumBytes) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray(), new() { MaxDepth = 8 });
            CheckShape(document.RootElement);
            var envelope = document.RootElement.Deserialize<Envelope>(Json) ?? throw Invalid();
            if (envelope.Format is not (LegacyFormat or ExactFormat or LegacyOptionsFormat or LegacyPathOptionsFormat or ExactOuterFormat or LegacyOuterFormat) || envelope.Expression is not { Length: > 0 and <= 4096 } ||
                envelope.Sources is not { Length: > 0 and <= ReferenceFileListExpansion.MaximumSources }) throw Invalid();
            if (envelope.Format is not (ExactOuterFormat or LegacyOuterFormat) && document.RootElement.TryGetProperty("outerOptions", out _)) throw Invalid();
            if (envelope.Format is ExactOuterFormat or LegacyOuterFormat && envelope.OuterOptions is null) throw Invalid();
            envelope.OuterOptions?.Validate(envelope.Wildcards);
            if (envelope.Format is LegacyFormat or ExactFormat && document.RootElement.GetProperty("sources").EnumerateArray().Any(source =>
                source.ValueKind != JsonValueKind.Object || source.TryGetProperty("legacyLineLength", out _) || source.TryGetProperty("legacyDefaultNearGap", out _) ||
                source.TryGetProperty("legacyLikeProfile", out _))) throw Invalid();
            var inputs = new List<ReferenceFileListInput>(envelope.Sources.Length);
            long total = 0;
            foreach (var source in envelope.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (source is null || source.OriginalBytes is not { Length: > 0 and <= WordListContract.MaximumBytes } ||
                    (total += source.OriginalBytes.Length) > WordListContract.MaximumBytes) throw Invalid();
                var reference = WordListContract.CopyReference(new()
                { Path = source.Path, Encoding = source.Encoding, PreviewSha256 = source.PreviewSha256 });
                var decoded = WordListText.Read(source.OriginalBytes, source.Encoding, WordListKind.Content, cancellationToken);
                if (decoded.Encoding != source.SourceEncoding) throw Invalid();
                var converted = ReferenceWordListConverter.ConvertEntries(decoded.Entries, source.Wildcards,
                    source.RequireAll, source.NormalizeQuotes, cancellationToken, legacyLineLength: source.LegacyLineLength,
                    legacyDefaultNearGap: source.LegacyDefaultNearGap, legacyLikeProfile: source.LegacyLikeProfile);
                var snapshot = new WordListSnapshot
                {
                    Path = reference.Path, Encoding = source.SourceEncoding, Sha256 = source.Sha256,
                    Bytes = source.OriginalBytes.Length, Entries = decoded.Entries.Length,
                    Modified = source.Modified, LoadedAt = source.LoadedAt, ChangedSincePreview = source.ChangedSincePreview
                };
                inputs.Add(new(reference, new(snapshot, converted.Condition, converted.Issues)
                { OriginalBytes = source.OriginalBytes }, source.Wildcards, source.RequireAll, source.NormalizeQuotes)
                { LegacyLineLength = source.LegacyLineLength, LegacyDefaultNearGap = source.LegacyDefaultNearGap,
                    LegacyLikeProfile = source.LegacyLikeProfile });
            }
            // Rebuild from the saved bytes only. Never reopen paths found in a saved document.
            return new(envelope.Expression, envelope.Wildcards,
                ReferenceFileListExpansion.ExpandDecoded(envelope.Expression, envelope.Wildcards, inputs,
                    envelope.Format is ExactFormat or LegacyOptionsFormat or ExactOuterFormat, envelope.OuterOptions, cancellationToken));
        }
        catch (JsonException error) { throw Invalid(error); }
    }

    private static void CheckShape(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Length > 32 || !names.Add(property.Name) || names.Count > 16) throw Invalid();
                CheckShape(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            if (element.GetArrayLength() > ReferenceFileListExpansion.MaximumSources) throw Invalid();
            foreach (var item in element.EnumerateArray()) CheckShape(item);
        }
    }

    private sealed record Envelope(
        [property: JsonRequired] string Format,
        [property: JsonRequired] string Expression,
        [property: JsonRequired] bool Wildcards,
        [property: JsonRequired] Source[] Sources)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FileListOuterOptions? OuterOptions { get; init; }
    }

    private sealed record Source(
        [property: JsonRequired] string Path,
        [property: JsonRequired] WordListEncoding Encoding,
        [property: JsonRequired] string? PreviewSha256,
        [property: JsonRequired] string SourceEncoding,
        [property: JsonRequired] string Sha256,
        [property: JsonRequired] DateTimeOffset Modified,
        [property: JsonRequired] DateTimeOffset LoadedAt,
        [property: JsonRequired] bool ChangedSincePreview,
        [property: JsonRequired] byte[] OriginalBytes,
        [property: JsonRequired] bool Wildcards,
        [property: JsonRequired] bool RequireAll,
        [property: JsonRequired] bool NormalizeQuotes)
    {
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? LegacyLineLength { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? LegacyDefaultNearGap { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? LegacyLikeProfile { get; init; }
    }

    private static ArgumentException Invalid(Exception? inner = null) => new("FILELIST 来源快照无效或版本不支持。", inner);
}
