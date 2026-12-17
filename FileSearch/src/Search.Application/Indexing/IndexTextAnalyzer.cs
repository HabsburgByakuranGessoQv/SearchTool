using System.Collections.ObjectModel;
using System.Text;
using Search.Contracts;

namespace Search.Application.Indexing;

internal enum IndexTextReadState { Complete, CharacterLimit, TermLimit, MalformedText, UncoveredRanges }

internal sealed record IndexTextLimits(long MaximumCharacters = 64L * 1024 * 1024,
    int MaximumTerms = 65536, long MaximumTermBytes = 16L * 1024 * 1024)
{
    internal void Validate()
    {
        if (MaximumCharacters is < 1 or > 128L * 1024 * 1024 || MaximumTerms is < 1 or > 131072 ||
            MaximumTermBytes is < 1 or > 64L * 1024 * 1024)
            throw new ArgumentException("索引文字预算无效。");
    }
}

// Adjacent Unicode scalar pairs are only necessary conditions for literal
// matching. There are no stop words, normalization, word-boundary assumptions,
// saved matching decisions, paths, or plaintext document snapshots here.
internal sealed class IndexTextProjection
{
    private IndexTextProjection(IndexTextReadState state, long characters, string[] terms, long bytes)
    {
        State = state; Characters = characters; Terms = Array.AsReadOnly(terms); AccountedBytes = bytes;
    }
    internal IndexTextReadState State { get; }
    internal long Characters { get; }
    internal ReadOnlyCollection<string> Terms { get; }
    internal long AccountedBytes { get; }
    internal static IndexTextProjection Incomplete(IndexTextReadState state, long characters) => new(state, characters, [], 0);
    internal static IndexTextProjection Complete(long characters, HashSet<string> terms, long bytes) =>
        new(IndexTextReadState.Complete, characters, terms.Order(StringComparer.Ordinal).ToArray(), bytes);
}

internal static class IndexTextAnalyzer
{
    // The owner must confirm source identity, coverage and reader cleanup before
    // admitting this projection to a generation. This method never owns reader.
#if SEARCHTOOL_RUST_INDEX_EXPERIMENT
    // The comparison selector exists only in the explicitly experimental
    // build and only for the dedicated offline QA account. No release flag.
    private static readonly IndexPairMode? QaMode = Environment.UserName == "FileSearchQA"
        ? Environment.GetEnvironmentVariable("FILESEARCH_INDEX_PAIR_QA_MODE") switch
        {
            "Original" => IndexPairMode.Original,
            "Managed" => IndexPairMode.Managed,
            "Native" => IndexPairMode.Native,
            _ => null
        } : null;
    internal static async Task<IndexTextProjection> ReadAsync(TextReader reader, IReadOnlyList<ContentRange> ranges,
        IndexTextLimits limits, CancellationToken token)
    {
        var before = IndexPairBlock.NativeBlocks;
        var result = await ReadExperimentalAsync(reader, ranges, limits, token, QaMode ?? IndexPairMode.Native).ConfigureAwait(false);
        if (QaMode is { } mode)
        {
            // No source paths, document text or term contents. Actual builder
            // calls are sequential in the owned ordinary-file benchmark.
            Console.Error.WriteLine($"INDEX_PAIR_QA mode={mode} state={result.State} units={result.Characters} terms={result.Terms.Count} nativeBlocks={IndexPairBlock.NativeBlocks-before}");
        }
        return result;
    }
    internal static async Task<IndexTextProjection> ReadExperimentalAsync(TextReader reader, IReadOnlyList<ContentRange> ranges,
        IndexTextLimits limits, CancellationToken token, IndexPairMode mode)
#else
    internal static async Task<IndexTextProjection> ReadAsync(TextReader reader, IReadOnlyList<ContentRange> ranges,
        IndexTextLimits limits, CancellationToken token)
#endif
    {
        ArgumentNullException.ThrowIfNull(reader); ArgumentNullException.ThrowIfNull(ranges);
        ArgumentNullException.ThrowIfNull(limits); limits.Validate();
        var frozen = ValidateRanges(ranges);
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new char[8192];
#if SEARCHTOOL_RUST_INDEX_EXPERIMENT
        using var pairs = mode == IndexPairMode.Original ? null : new IndexPairBlock(mode);
#endif
        long position = 0, bytes = 0;
        var rangeIndex = 0;
        char? high = null; var highRegion = -1; var previousRegion = -1; string? previous = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0) break;
#if SEARCHTOOL_RUST_INDEX_EXPERIMENT
            // Only whole, unscoped, well-formed blocks can use the accelerator.
            // The old path consumes a rejected block unchanged, preserving exact
            // character/term-limit order and split-surrogate/range semantics.
            if (pairs is not null && count >= 64 && frozen.Length == 0 && high is null &&
                count <= limits.MaximumCharacters - position &&
                pairs.TryCollect(buffer, count, previous, out var written, out var last))
            {
                token.ThrowIfCancellationRequested();
                for (var i = 0; i < written; i++)
                {
                    if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                    var pair = pairs[i];
                    var term = IndexPairBlock.Term(pair);
                    // Keep .NET's exact OrdinalIgnoreCase equality and the first
                    // spelling/position. Rust never chooses a case normalization.
                    if (terms.Add(term))
                    {
                        bytes = checked(bytes + 128L + 2L * term.Length);
                        if (terms.Count > limits.MaximumTerms || bytes > limits.MaximumTermBytes)
                            return IndexTextProjection.Incomplete(IndexTextReadState.TermLimit, position + pair.End);
                    }
                }
                position += count; previous = last.ToString(); previousRegion = 0;
                continue;
            }
#endif
            for (var index = 0; index < count; index++)
            {
                if ((position & 4095) == 0) token.ThrowIfCancellationRequested();
                if (position >= limits.MaximumCharacters)
                    return IndexTextProjection.Incomplete(IndexTextReadState.CharacterLimit, position);
                var region = Region(position);
                var character = buffer[index]; position++;
                Rune rune;
                if (high is { } leading)
                {
                    if (!char.IsLowSurrogate(character) || highRegion != region)
                        return IndexTextProjection.Incomplete(IndexTextReadState.MalformedText, position);
                    rune = new Rune(leading, character); high = null;
                }
                else if (char.IsHighSurrogate(character))
                {
                    high = character; highRegion = region;
                    continue;
                }
                else
                {
                    if (char.IsLowSurrogate(character))
                        return IndexTextProjection.Incomplete(IndexTextReadState.MalformedText, position);
                    rune = new Rune(character);
                }
                if (region < 0) { previous = null; previousRegion = -1; continue; }
                var current = rune.ToString();
                if (previous is not null && previousRegion == region)
                {
                    var term = previous + current;
                    if (terms.Add(term))
                    {
                        bytes = checked(bytes + 128L + 2L * term.Length);
                        if (terms.Count > limits.MaximumTerms || bytes > limits.MaximumTermBytes)
                            return IndexTextProjection.Incomplete(IndexTextReadState.TermLimit, position);
                    }
                }
                previous = current; previousRegion = region;
            }
        }
        token.ThrowIfCancellationRequested();
        if (high is not null) return IndexTextProjection.Incomplete(IndexTextReadState.MalformedText, position);
        if (frozen.Length > 0 && frozen[^1].Offset + frozen[^1].Length > position)
            return IndexTextProjection.Incomplete(IndexTextReadState.UncoveredRanges, position);
        var result = IndexTextProjection.Complete(position, terms, bytes);
        token.ThrowIfCancellationRequested();
        return result;

        int Region(long offset)
        {
            if (frozen.Length == 0) return 0;
            while (rangeIndex < frozen.Length && offset >= frozen[rangeIndex].Offset + frozen[rangeIndex].Length) rangeIndex++;
            return rangeIndex < frozen.Length && offset >= frozen[rangeIndex].Offset ? rangeIndex : -1;
        }
    }

    internal static string[]? QueryTerms(string literal)
    {
        if (literal is null || literal.Length is 0 or > 1024 || !PreviewLayoutContract.WellFormed(literal))
            throw new ArgumentException("索引查询文字无效。");
        string? previous = null;
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rune in literal.EnumerateRunes())
        {
            var current = rune.ToString();
            if (previous is not null) terms.Add(previous + current);
            previous = current;
        }
        // A single Unicode scalar, including one supplementary character,
        // requires direct reading rather than becoming a false empty result.
        return terms.Count == 0 ? null : terms.ToArray();
    }

    private static ContentRange[] ValidateRanges(IReadOnlyList<ContentRange> ranges)
    {
        if (ranges.Count > 10000) throw new ArgumentException("索引文字范围过多。");
        var result = ranges.ToArray();
        long end = 0;
        foreach (var range in result)
        {
            if (range is null || range.Offset < end || range.Length < 0 || range.Offset > long.MaxValue - range.Length)
                throw new ArgumentException("索引文字范围无效。");
            end = range.Offset + range.Length;
        }
        return result;
    }
}

