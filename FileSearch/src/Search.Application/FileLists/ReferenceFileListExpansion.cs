using Search.Contracts;

namespace Search.Application;

public sealed record ReferenceFileListInput(WordListReference Reference, ReferenceWordListConversion Conversion,
    bool Wildcards = false, bool RequireAll = false, bool NormalizeQuotes = false)
{
    public int? LegacyLineLength { get; init; }
    public int? LegacyDefaultNearGap { get; init; }
    public int? LegacyLikeProfile { get; init; }
}
public sealed record ReferenceFileListExpansionResult(RuleCondition Condition, ReferenceFileListInput[] Sources)
{
    public bool ExactPaths { get; init; }
    public FileListOuterOptions? OuterOptions { get; init; }
}

/// <summary>
/// Expands only explicitly supplied, already converted body lists. It never reads paths or
/// recursively resolves a list. The caller must preserve Sources before publishing the condition.
/// </summary>
public static class ReferenceFileListExpansion
{
    public const int MaximumSources = 16;

    public static ReferenceFileListExpansionResult Expand(string expression, bool wildcards,
        IReadOnlyList<ReferenceFileListInput> sources, bool exactPaths = false, FileListOuterOptions? outerOptions = null,
        CancellationToken cancellationToken = default)
        => ExpandCore(expression, wildcards, sources, exactPaths, outerOptions, decodedInternally: false, cancellationToken);

    // Only the snapshot decoder may use conversions it just produced from its own bytes.
    internal static ReferenceFileListExpansionResult ExpandDecoded(string expression, bool wildcards,
        IReadOnlyList<ReferenceFileListInput> sources, bool exactPaths, FileListOuterOptions? outerOptions, CancellationToken cancellationToken)
        => ExpandCore(expression, wildcards, sources, exactPaths, outerOptions, decodedInternally: true, cancellationToken);

    private static ReferenceFileListExpansionResult ExpandCore(string expression, bool wildcards,
        IReadOnlyList<ReferenceFileListInput> sources, bool exactPaths, FileListOuterOptions? outerOptions, bool decodedInternally,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(sources);
        outerOptions?.Validate(wildcards);
        if (sources.Count is < 1 or > MaximumSources) throw Invalid();
        var comparer = exactPaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        string Key(string path) => exactPaths ? WordListContract.SourcePathKey(path) : path;
        var frozen = new Dictionary<string, ReferenceFileListInput>(comparer);
        var bytes = 0L;
        foreach (var item in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item is null || item.Conversion is null) throw Invalid();
            var reference = WordListContract.CopyReference(item.Reference);
            var supplied = item.Conversion;
            if (supplied.Condition is null || supplied.OriginalBytes is not { Length: > 0 and <= WordListContract.MaximumBytes } ||
                supplied.Source is null || supplied.Issues is null || supplied.Issues.Length != 0) throw Invalid();
            var copy = supplied with
            {
                Condition = RuleTemplates.Copy(supplied.Condition),
                Source = supplied.Source with { },
                OriginalBytes = supplied.OriginalBytes.ToArray(),
                Issues = supplied.Issues.ToArray()
            };
            // Validate both the explicit interpretation and the independently rebuilt condition.
            if (!LegacyWordPatternContract.IsValidLineLength(item.LegacyLineLength) ||
                item.LegacyLineLength is not null && !item.Wildcards ||
                !NearConditionContract.IsValidLegacyDefault(item.LegacyDefaultNearGap, false) || item.LegacyLikeProfile is < 0 or > 2) throw Invalid();
            ReferenceWordListContract.Validate(copy, reference, item.LegacyLikeProfile, false, item.Wildcards, item.LegacyLineLength, true);
            if (!decodedInternally)
            {
                var decoded = WordListText.Read(copy.OriginalBytes, reference.Encoding, WordListKind.Content, cancellationToken);
                var rebuilt = ReferenceWordListConverter.ConvertEntries(decoded.Entries, item.Wildcards,
                    item.RequireAll, item.NormalizeQuotes, cancellationToken, legacyLineLength: item.LegacyLineLength,
                    legacyDefaultNearGap: item.LegacyDefaultNearGap, legacyLikeProfile: item.LegacyLikeProfile);
                if (decoded.Encoding != copy.Source.Encoding || decoded.Entries.Length != copy.Source.Entries ||
                    rebuilt.Condition is null || rebuilt.Issues.Length != 0 ||
                    RuleTextSource.BodyKey(rebuilt.Condition) != RuleTextSource.BodyKey(copy.Condition)) throw Invalid();
            }
            if ((bytes += copy.OriginalBytes.Length) > WordListContract.MaximumBytes ||
                !frozen.TryAdd(Key(reference.Path), item with { Reference = reference, Conversion = copy })) throw Invalid();
        }
        cancellationToken.ThrowIfCancellationRequested();
        var used = new HashSet<string>(comparer);
        var condition = ReferenceBooleanExpression.Convert(expression, wildcards, regexOperands: false,
            legacyLineLength: outerOptions?.LegacyLineLength, legacyDefaultNearGap: outerOptions?.LegacyDefaultNearGap,
            legacyLikeProfile: outerOptions?.LegacyLikeProfile, fileListResolver: path =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!frozen.TryGetValue(Key(path), out var input))
                    throw new ArgumentException("FILELIST 来源尚未完整冻结，请先读取并核对该词表。");
                used.Add(Key(path));
                // Every occurrence gets its own tree; NOT and grouping remain structural.
                return RuleTemplates.Copy(input.Conversion.Condition!);
            });
        if (used.Count != frozen.Count) throw new ArgumentException("提供了表达式未引用的词表，请核对来源清单。");
        var nodes = 0; var words = 0; var characters = 0;
        Count(condition, 0);
        if (System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(condition, Protocol.Json).Length > Protocol.MaxFrameBytes)
            throw Invalid();
        cancellationToken.ThrowIfCancellationRequested();
        return new(condition, frozen.Values.ToArray()) { ExactPaths = exactPaths, OuterOptions = outerOptions };

        void Count(RuleCondition node, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth >= 64 || ++nodes > 2048) throw Invalid();
            foreach (var word in node.Words)
                if (++words > 4096 || (characters += word.Length) > 1048576) throw Invalid();
            foreach (var child in node.Children) Count(child, depth + 1);
        }
    }

    private static ArgumentException Invalid() => new("FILELIST 来源不完整、重复或超过限制，请分批核对。");
}
