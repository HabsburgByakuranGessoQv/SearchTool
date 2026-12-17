using System.Buffers;
using System.Text;
using System.Text.Json.Serialization;

namespace Search.Engine;

internal sealed class FuzzyCapacityExceededException() : ArgumentException("近似文字条件过多，请拆分使用。", "condition") { }

public enum ConditionKind { Words, All, Any, Not, FuzzyText, LegacyWordPattern, Near, LineRange, VisualPattern }

public sealed record Condition(
    ConditionKind Kind,
    string[]? Words = null,
    Condition[]? Children = null,
    bool RequireAll = false,
    bool WholeWords = false,
    FuzzyTextPattern? FuzzyText = null)
{
    public BodyLineRange? BodyLines { get; init; }
    public bool BodyLineByLine { get; init; }
    public int? MaximumGap { get; init; }
    public bool SeparateNearTerms { get; init; }
    internal int? LegacyLineLength { get; init; }
    public BodyLineRange? LineRange { get; init; }
    internal PatternDefinition? VisualPattern { get; init; }
}

public sealed record BodyLineRange(int First, int? Last = null);

public enum MatchDecision { Matched, NotMatched, Undetermined }
[Flags]
public enum MatchSource : byte { None = 0, Body = 1, FileName = 2, FolderPath = 4 }
public sealed record MetadataText(string FileName, string FolderPath);
public sealed record ConditionInput(Condition Condition, bool MatchCase = false, MatchSource MetadataSources = MatchSource.None);
public sealed record RuleEvaluation(MatchDecision Decision, long Count, bool CountComplete);
/// <summary>Word slots and children follow the original condition order; truth comes from the complete scan state, not bounded evidence.</summary>
public sealed record ConditionEvaluation(MatchDecision Decision, MatchDecision[] Words, ConditionEvaluation[] Children,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MatchSource[]? WordSources = null);

/// <summary>Offset and Length use original UTF-16 code units; Word contains the actual matched text.</summary>
public sealed record MatchOccurrence(long Offset, int Length, string Word)
{
    public int[] RuleIndexes { get; init; } = [];
}
public sealed record MetadataOccurrence(MatchSource Source, int Offset, int Length, string Word)
{
    public int[] RuleIndexes { get; init; } = [];
}

/// <summary>
/// Count is the union of positive text spans, including evidence for unsatisfied branches.
/// NOT contributes no spans unless another NOT makes the literal positive again.
/// Evidence is bounded independently from Count. CountComplete describes the supplied content.
/// </summary>
public sealed record MatchEvaluation(
    MatchDecision Decision,
    long Count,
    IReadOnlyList<MatchOccurrence> Occurrences,
    bool CountComplete)
{
    public IReadOnlyList<RuleEvaluation> Rules { get; init; } = [];
    public ConditionEvaluation[] Explanations { get; init; } = [];
    // Body evidence remains in Count/Occurrences; this summary contains only positive metadata sources.
    public MatchSource MetadataSources { get; init; }
    public IReadOnlyList<MetadataOccurrence> MetadataOccurrences { get; init; } = [];
}

/// <summary>A reusable, immutable text condition. Evaluations never dispose the caller's reader.</summary>
public sealed partial class CompiledCondition
{
    private const int BlockSize = 8192;
    private const int MaximumEvidence = 10000;
    private readonly RuleNode[] roots;
    internal int RootCount => roots.Length;
    private readonly MatchSource[] rootSources;
    private readonly ulong fileNameRoots, folderPathRoots;
    private readonly BodyLineRange?[] bodyLines;
    private readonly ulong scopedRoots;
    private readonly ulong lineByLineRoots;
    private readonly ulong nestedLineRoots;
    private readonly BodyLineRange?[]? wordLines;
    private readonly BodyLineRange?[] wordBodyLines;
    private readonly bool[] wordPerLine;
    private readonly long[] lineBoundaries;
    private readonly Func<Stream>? openLineScratch;
    private readonly bool requireAll;
    private readonly string[] words;
    private readonly ulong[] positiveRoots;
    private readonly ulong[] wordRoots;
    private readonly StringComparison[] comparisons;
    private readonly bool[] wholeWords;
    private readonly bool hasWholeWords;
    private readonly WordGroup[] wordGroups;
    private readonly int overlap;
    private readonly int[] literalIds;
    private readonly int[] patternIds;
    private readonly LegacyWordPattern?[] legacyPatterns;
    private readonly int[] legacyLineLengths;
    private readonly ulong legacyLineRoots;
    private readonly VisualMatcher?[] visualPatterns;
    private readonly ulong visualRoots;
#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
    private readonly bool usePatternPrefilter;
#endif
    private readonly CompiledFuzzyText[] fuzzyPatterns;
    private readonly int fuzzyHorizon;
    private readonly NearPair[] nearPairs;
    private readonly NearLink[][] nearLinks;
    private readonly int nearHistory;
    private readonly ulong nearRoots;

    private sealed class WordGroup
    {
        public readonly int[] Ids;
        public readonly SearchValues<string>? Values;
        public readonly WordGroup[] Children;
        public readonly ulong Roots;

        public WordGroup(int[] ids, string[] words, ulong[] wordRoots, StringComparison comparison, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ids.Length <= 16)
            {
                Ids = ids;
                Children = [];
                foreach (var id in ids) Roots |= wordRoots[id];
                return;
            }
            Ids = [];
            Values = SearchValues.Create(ids.Select(id => FilterPrefix(words[id])).ToArray(), comparison);
            var middle = ids.Length / 2;
            Children = [new(ids[..middle], words, wordRoots, comparison, cancellationToken),
                new(ids[middle..], words, wordRoots, comparison, cancellationToken)];
            Roots = Children[0].Roots | Children[1].Roots;
        }

        private static string FilterPrefix(string word)
        {
            var length = Math.Min(8, word.Length);
            // A prefix can rule out a group without compiling whole long words; never split a surrogate pair.
            if (length < word.Length && char.IsHighSurrogate(word[length - 1]) && char.IsLowSurrogate(word[length])) length++;
            return word[..length];
        }
    }

    public bool UsesMetadata => (fileNameRoots | folderPathRoots) != 0;

    private CompiledCondition(RuleNode[] roots, MatchSource[] rootSources, BodyLineRange?[] bodyLines,
        ulong lineByLineRoots, bool requireAll, Compiler builder, Func<Stream>? openLineScratch, CancellationToken cancellationToken,
        bool usePatternPrefilter)
    {
        cancellationToken.ThrowIfCancellationRequested();
        this.roots = roots;
        this.rootSources = rootSources;
        this.bodyLines = bodyLines;
        this.lineByLineRoots = lineByLineRoots;
        this.openLineScratch = openLineScratch;
#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
        this.usePatternPrefilter = usePatternPrefilter;
#endif
        nestedLineRoots = builder.NestedLineRoots;
        wordLines = nestedLineRoots == 0 ? null : builder.WordLines.ToArray();
        wordBodyLines = builder.WordBodyLines.ToArray();
        wordPerLine = builder.WordPerLine.ToArray();
        if (nestedLineRoots != 0)
        {
            var boundaries = new SortedSet<long>(builder.LineBoundaries);
            foreach (var range in bodyLines.OfType<BodyLineRange>()) AddBoundaries(boundaries, range);
            lineBoundaries = boundaries.ToArray();
        }
        else lineBoundaries = [];
        for (var i = 0; i < rootSources.Length; i++)
        {
            if ((rootSources[i] & MatchSource.FileName) != 0) fileNameRoots |= 1UL << i;
            if ((rootSources[i] & MatchSource.FolderPath) != 0) folderPathRoots |= 1UL << i;
            if (bodyLines[i] is not null) scopedRoots |= 1UL << i;
        }
        this.requireAll = requireAll;
        words = builder.Words.ToArray();
        positiveRoots = builder.PositiveRoots.ToArray();
        wordRoots = builder.WordRoots.ToArray();
        comparisons = builder.Comparisons.ToArray();
        wholeWords = builder.WholeWords.ToArray();
        hasWholeWords = wholeWords.Any(value => value);
        legacyPatterns = builder.LegacyPatterns.ToArray();
        legacyLineLengths = legacyPatterns.Select(pattern => pattern?.LineLength).OfType<int>().Distinct().ToArray();
        visualPatterns = builder.VisualPatterns.ToArray();
        patternIds = Enumerable.Range(0, words.Length).Where(id => legacyPatterns[id] is not null || visualPatterns[id] is not null).ToArray();
        literalIds = Enumerable.Range(0, words.Length).Where(id => builder.FuzzyWords[id] is null && legacyPatterns[id] is null &&
            visualPatterns[id] is null).ToArray();
        foreach (var id in patternIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (visualPatterns[id] is not null) visualRoots |= wordRoots[id];
            if (legacyPatterns[id]?.LineLength is not null) legacyLineRoots |= wordRoots[id];
        }
        fuzzyPatterns = builder.FuzzyWords.OfType<CompiledFuzzyText>().ToArray();
        nearPairs = builder.NearPairs.ToArray();
        if (nearPairs.Length != 0)
        {
            var links = new List<NearLink>?[words.Length];
            for (var pairId = 0; pairId < nearPairs.Length; pairId++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pair = nearPairs[pairId];
                nearRoots |= pair.Root;
                (links[pair.Left] ??= []).Add(new(pairId, pair.Right, pairId * 2));
                if (pair.Right != pair.Left) (links[pair.Right] ??= []).Add(new(pairId, pair.Left, pairId * 2 + 1));
            }
            nearLinks = links.Select(value => value?.ToArray() ?? []).ToArray();
            nearHistory = nearPairs.Max(pair => pair.Gap + Math.Max(words[pair.Left].Length, words[pair.Right].Length) + 2);
        }
        else nearLinks = [];
        fuzzyHorizon = fuzzyPatterns.Length == 0 ? 0 : 2 * fuzzyPatterns.Max(pattern => pattern.Length + 3 * pattern.MaxEdits + 3);
        wordGroups = literalIds.Length < 32 ? [] : literalIds
            .GroupBy(id => comparisons[id]).Select(group => new WordGroup(group.ToArray(), words, wordRoots, group.Key, cancellationToken)).ToArray();
        // Whole words need the next complete scalar as well as the literal before a start is final.
        overlap = Math.Max(Math.Max(words.Max(word => word.Length) - 1 + (hasWholeWords ? 2 : 0), fuzzyHorizon),
            legacyPatterns.Any(pattern => pattern is not null) ? LegacyWordPattern.MaximumSpan - 1 : 0);
        if (visualRoots != 0)
            overlap = Math.Max(overlap, visualPatterns.OfType<VisualMatcher>().Max(pattern => pattern.Definition.MaximumWidth));
        if (nearPairs.Length != 0)
            overlap = Math.Max(overlap, nearPairs.Max(pair => pair.Gap + words[pair.Left].Length + words[pair.Right].Length + 2));
        cancellationToken.ThrowIfCancellationRequested();
#if SEARCHTOOL_RUST_LITERAL_EXPERIMENT
        InitializeNativeLiteral();
#endif
    }

    public static CompiledCondition Compile(Condition condition, bool matchCase = false)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return CompileMany([new(condition, matchCase)], requireAll: false);
    }

    public static CompiledCondition CompileMany(IReadOnlyList<ConditionInput> inputs, bool requireAll) =>
        CompileMany(inputs, requireAll, openLineScratch: null);

    internal static CompiledCondition CompileMany(IReadOnlyList<ConditionInput> inputs, bool requireAll, Func<Stream>? openLineScratch,
        CancellationToken cancellationToken = default, bool allowExpandedLegacy = false)
        => CompileManyCore(inputs, requireAll, openLineScratch, cancellationToken, allowExpandedLegacy, usePatternPrefilter: true);

#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
    // Per-program control, not a mutable process-wide setting. Only the
    // explicitly enabled comparison assembly can use the experiment API.
    internal static CompiledCondition CompilePatternExperiment(Condition condition, bool matchCase, bool usePatternPrefilter)
        => CompileManyCore([new(condition, matchCase)], false, null, default, false, usePatternPrefilter);
#endif

    private static CompiledCondition CompileManyCore(IReadOnlyList<ConditionInput> inputs, bool requireAll, Func<Stream>? openLineScratch,
        CancellationToken cancellationToken, bool allowExpandedLegacy, bool usePatternPrefilter)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        cancellationToken.ThrowIfCancellationRequested();
        if (inputs.Count is < 1 or > 64) throw new ArgumentException("请选择1至64组有效条件。", nameof(inputs));
        var builder = new Compiler(cancellationToken, allowExpandedLegacy);
        var roots = new RuleNode[inputs.Count];
        var rootSources = new MatchSource[inputs.Count];
        var bodyLines = new BodyLineRange?[inputs.Count];
        ulong lineByLineRoots = 0;
        for (var index = 0; index < inputs.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = inputs[index] ?? throw new ArgumentException("查找条件无效。", nameof(inputs));
            var condition = input.Condition ?? throw new ArgumentException("查找条件无效。", nameof(inputs));
            if ((input.MetadataSources & ~(MatchSource.FileName | MatchSource.FolderPath)) != 0)
                throw new ArgumentException("名称和所在位置来源无效。", nameof(inputs));
            if (condition.BodyLines is { } lines && (lines.First < 1 || lines.Last < lines.First) ||
                (condition.BodyLines is not null || condition.BodyLineByLine || condition.Kind is ConditionKind.Near or ConditionKind.LineRange or ConditionKind.VisualPattern) &&
                input.MetadataSources != MatchSource.None)
                throw new ArgumentException("请检查逐行判断或正文行范围，关闭同时查文件名和所在位置。", nameof(inputs));
            bodyLines[index] = condition.BodyLines;
            if (condition.BodyLineByLine) lineByLineRoots |= 1UL << index;
            rootSources[index] = MatchSource.Body | input.MetadataSources;
            roots[index] = builder.Visit(condition, depth: 1, negated: false, input.MatchCase, index, bodyLines[index], condition.BodyLineByLine);
        }
        return new(roots, rootSources, bodyLines, lineByLineRoots, requireAll, builder, openLineScratch, cancellationToken, usePatternPrefilter);
    }

    public MatchEvaluation Evaluate(string text, bool complete = true, int maxEvidence = 200,
        Func<long, int, bool>? occurrenceAllowed = null, bool explain = false, MetadataText? metadata = null,
        ulong activeRoots = ulong.MaxValue, TextLineBreaks lineBreaks = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        using var reader = new StringReader(text);
        using var scan = NewScan(maxEvidence, occurrenceAllowed, explain, activeRoots, lineBreaks: lineBreaks);
        var lookahead = BodyLookahead(activeRoots, lineBreaks);
        scan.ProcessMetadata(metadata, CancellationToken.None);
        var buffer = new char[BlockSize];
        var pending = string.Empty;
        long readTotal = 0;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) != 0)
        {
            var block = string.Concat(pending.AsSpan(), buffer.AsSpan(0, read));
            var starts = Math.Max(0, block.Length - lookahead);
            starts = scan.Process(block, readTotal - pending.Length, starts, CancellationToken.None);
            readTotal += read;
            pending = block[starts..];
        }
        var final = CompleteTextPrefix(pending, complete, lookahead != overlap);
        scan.Process(final, readTotal - pending.Length, final.Length, CancellationToken.None, complete, finalBlock: true);
        return scan.Finish(complete, CancellationToken.None);
    }

    public Task<MatchEvaluation> EvaluateAsync(
        TextReader reader,
        bool complete = true,
        int maxEvidence = 200,
        CancellationToken cancellationToken = default,
        Func<bool>? completionProvider = null,
        Func<long, int, bool>? occurrenceAllowed = null,
        bool explain = false,
        MetadataText? metadata = null,
        ulong activeRoots = ulong.MaxValue, TextLineBreaks lineBreaks = default)
    {
#if SEARCHTOOL_RUST_LITERAL_EXPERIMENT
        if (nativeLiteral is not null && occurrenceAllowed is null && metadata is null &&
            (activeRoots == 1 || activeRoots == ulong.MaxValue) && maxEvidence is >= 0 and <= MaximumEvidence)
            return EvaluateNativeLiteralAsync(reader, complete, maxEvidence, cancellationToken, completionProvider, explain, activeRoots, lineBreaks);
#endif
        return EvaluateCoreAsync(reader, complete, maxEvidence, cancellationToken, completionProvider,
            occurrenceAllowed, explain, metadata, activeRoots, null, lineBreaks: lineBreaks);
    }

    // The caller must pass one complete logical line without its separator.
    internal Task<MatchEvaluation> EvaluateIsolatedLineAsync(TextReader reader, long lineNumber, int maxEvidence,
        Func<long, int, bool>? occurrenceAllowed, TextLineBreaks lineBreaks, CancellationToken token,
        ulong activeRoots = ulong.MaxValue)
    {
        if (lineNumber < 1) throw new ArgumentOutOfRangeException(nameof(lineNumber));
        if (lineByLineRoots != 0 || UsesMetadata) throw new InvalidOperationException("单行匹配条件无效。");
        return EvaluateCoreAsync(reader, true, maxEvidence, token, null, occurrenceAllowed, false, null,
            activeRoots, null, lineBreaks: lineBreaks, initialLine: lineNumber, isolatedLine: true);
    }

    internal Task<MatchEvaluation> EvaluateAlternativeEvidenceAsync(TextReader reader,
        Action<long, int, int, ulong, string, int> observe, CancellationToken cancellationToken,
        Func<bool> completionProvider, Func<long, int, bool>? occurrenceAllowed = null,
        MetadataText? metadata = null, ulong activeRoots = ulong.MaxValue, int maxEvidence = 0, bool explain = false,
        ulong evidenceRoots = ulong.MaxValue, TextLineBreaks lineBreaks = default)
    {
        ArgumentNullException.ThrowIfNull(observe);
        ArgumentNullException.ThrowIfNull(completionProvider);
        return EvaluateCoreAsync(reader, false, maxEvidence, cancellationToken, completionProvider,
            occurrenceAllowed, explain, metadata, activeRoots, null, alternativeEvidence: observe, lineBreaks: lineBreaks, evidenceRoots: evidenceRoots);
    }

    private async Task<MatchEvaluation> EvaluateCoreAsync(
        TextReader reader, bool complete, int maxEvidence, CancellationToken cancellationToken,
        Func<bool>? completionProvider, Func<long, int, bool>? occurrenceAllowed, bool explain,
        MetadataText? metadata, ulong activeRoots, EarlyStop? earlyStop, NavigationCollector? navigation = null,
        Action<long, int, int, ulong, string, int>? alternativeEvidence = null, TextLineBreaks lineBreaks = default,
        ulong evidenceRoots = ulong.MaxValue, long initialLine = 1, bool isolatedLine = false)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var byteLayout = (legacyLineRoots & activeRoots) != 0 && reader is ILegacyTextByteLayoutReader layoutReader
            ? layoutReader.LegacyByteLayout : LegacyTextByteLayout.None;
        var byteOrigin = isolatedLine && reader is ILegacyTextByteOriginReader originReader ? originReader.LegacyByteOrigin : 0;
        var byteLineCharacters = isolatedLine && reader is ILegacyTextByteOriginReader lineReader ? lineReader.LegacyLineCharacters : (long?)null;
        var byteLineHasCrLf = isolatedLine && reader is ILegacyTextByteOriginReader crLfReader && crLfReader.LegacyLineHasCrLf;
        if (isolatedLine && (legacyLineRoots & activeRoots) != 0 && reader is ILegacyTextByteOriginReader &&
            byteLayout == LegacyTextByteLayout.None)
            throw new ArgumentException("正文的原始字节位置无法确认。");
        using var scan = NewScan(maxEvidence, occurrenceAllowed, explain, activeRoots, navigation, alternativeEvidence, lineBreaks, byteLayout, evidenceRoots,
            initialLine, isolatedLine, byteOrigin, byteLineCharacters, byteLineHasCrLf);
        var lookahead = BodyLookahead(activeRoots, lineBreaks);
        scan.ProcessMetadata(metadata, cancellationToken);
        if (earlyStop?.TryStop(scan, 0, 0, cancellationToken) == true)
            return scan.Finish(false, cancellationToken);
        var buffer = new char[BlockSize];
        var pending = string.Empty;
        long readTotal = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (read == 0)
                break;
            var block = string.Concat(pending.AsSpan(), buffer.AsSpan(0, read));
            var starts = Math.Max(0, block.Length - lookahead);
            starts = scan.Process(block, readTotal - pending.Length, starts, cancellationToken);
            readTotal += read;
            pending = block[starts..];
            if (earlyStop?.TryStop(scan, readTotal, readTotal - pending.Length, cancellationToken) == true)
                return scan.Finish(false, cancellationToken);
        }
        // Read coverage becomes final at EOF. An incomplete text tail cannot prove a word's right boundary.
        var needsCrLookahead = lookahead != overlap;
        // Fuzzy scanners also need the real EOF coverage to finalize their last
        // token. The synchronous path already supplies this value to Process.
        bool? knownCoverage = hasWholeWords || needsCrLookahead || fuzzyPatterns.Length != 0 ? completionProvider?.Invoke() ?? complete : null;
        var final = CompleteTextPrefix(pending, knownCoverage ?? true, needsCrLookahead);
        var finalStarts = scan.Process(final, readTotal - pending.Length, final.Length, cancellationToken,
            (hasWholeWords || fuzzyPatterns.Length != 0) && knownCoverage == true, finalBlock: true);
        var coverageComplete = knownCoverage ?? completionProvider?.Invoke() ?? complete;
        cancellationToken.ThrowIfCancellationRequested();
        earlyStop?.Observe(readTotal, readTotal - pending.Length + finalStarts);
        return scan.Finish(coverageComplete, cancellationToken);
    }

    private int BodyLookahead(ulong activeRoots, TextLineBreaks lineBreaks) => overlap +
        (lineBreaks.IgnoreCarriageReturn && ((scopedRoots | lineByLineRoots | nestedLineRoots | visualRoots | legacyLineRoots) & activeRoots) != 0 ? 1 : 0);

    // A CR at the end of an incomplete source could still be the first half of CRLF.
    private static string CompleteTextPrefix(string pending, bool complete, bool needsCrLookahead) =>
        !complete && needsCrLookahead && pending.EndsWith('\r') ? pending[..^1] : pending;

    private Scan NewScan(int maxEvidence, Func<long, int, bool>? occurrenceAllowed, bool explain, ulong activeRoots,
        NavigationCollector? navigation = null, Action<long, int, int, ulong, string, int>? alternativeEvidence = null,
        TextLineBreaks lineBreaks = default, LegacyTextByteLayout byteLayout = LegacyTextByteLayout.None,
        ulong evidenceRoots = ulong.MaxValue, long initialLine = 1, bool isolatedLine = false, long byteOrigin = 0,
        long? byteLineCharacters = null, bool byteLineHasCrLf = false)
    {
        if (maxEvidence < 0 || maxEvidence > MaximumEvidence)
            throw new ArgumentOutOfRangeException(nameof(maxEvidence), $"显示的命中位置数量必须在0至{MaximumEvidence}之间。");
        var validRoots = roots.Length == 64 ? ulong.MaxValue : (1UL << roots.Length) - 1;
        if (activeRoots != ulong.MaxValue && (activeRoots & ~validRoots) != 0)
            throw new ArgumentOutOfRangeException(nameof(activeRoots), "查找条件的适用范围无效。");
        return new Scan(this, maxEvidence, occurrenceAllowed, explain, activeRoots & validRoots, navigation, alternativeEvidence, lineBreaks, byteLayout, evidenceRoots & validRoots, initialLine, isolatedLine, byteOrigin, byteLineCharacters, byteLineHasCrLf);
    }

    private sealed class Scan(CompiledCondition owner, int maxEvidence, Func<long, int, bool>? occurrenceAllowed, bool explain,
        ulong activeRoots, NavigationCollector? navigation, Action<long, int, int, ulong, string, int>? alternativeEvidence,
        TextLineBreaks lineBreaks, LegacyTextByteLayout byteLayout, ulong evidenceRoots, long initialLine, bool isolatedLine,
        long byteOrigin, long? byteLineCharacters, bool byteLineHasCrLf) : IDisposable
    {
        // Interned words can belong to roots with different scopes; mask these bits when deciding each root.
        private readonly MatchSource[] found = new MatchSource[owner.words.Length];
        private readonly LineScopeCursor? lineScope = ((owner.scopedRoots | owner.lineByLineRoots | owner.nestedLineRoots) & activeRoots) == 0
            ? null : new(owner.bodyLines, owner.scopedRoots & activeRoots, lineBreaks, initialLine, isolatedLine);
        private readonly ulong[]? scopedBody = ((owner.scopedRoots | owner.lineByLineRoots | owner.nestedLineRoots) & activeRoots) == 0
            ? null : new ulong[owner.words.Length];
        private readonly PerLineState? perLine = (owner.lineByLineRoots & activeRoots) == 0
            ? null : new(owner, owner.lineByLineRoots & activeRoots, explain);
        private readonly NearWindow? near = (owner.nearRoots & activeRoots) == 0 ? null : new(owner, occurrenceAllowed);
        private readonly bool[]? nearMatched = (owner.nearRoots & activeRoots) == 0 ? null : new bool[owner.nearPairs.Length];
        private readonly PatternTextWindow? patternWindow = (owner.visualRoots & activeRoots) == 0 ? null : new(lineBreaks);
        private readonly Dictionary<int, LegacyLineWindows>? legacyWindows = (owner.legacyLineRoots & activeRoots) == 0 ? null :
            owner.legacyLineLengths.ToDictionary(length => length, length => new LegacyLineWindows(length, lineBreaks));
        private readonly LegacyByteSeams? legacyByteSeams = (owner.legacyLineRoots & activeRoots) != 0 &&
            byteLayout is (LegacyTextByteLayout.Utf8WithMark or LegacyTextByteLayout.Utf16WithMark)
                ? new(byteLayout, byteOrigin, byteLineCharacters, byteLineHasCrLf) : null;
        private bool visualPreviousCr;
        private readonly List<MatchOccurrence> evidence = new(Math.Min(maxEvidence, 200));
        private readonly List<MetadataOccurrence>? metadataEvidence = owner.UsesMetadata ? new(Math.Min(maxEvidence, 200)) : null;
        private MatchSource metadataSources;
        private readonly long[] ruleCounts = new long[owner.roots.Length];
        private bool useWordGroups = owner.wordGroups.Length != 0;
        private long count;
        private char beforeLast, last;
        private int precedingCharacters;
        private HybridSource? bodyHybrid;
        private Dictionary<int, long>? patternEnds;
        private bool invalidUtf16;
        private long lineBlockOffset;
        private string lineBlock = "";
        private Action<LineHit>? emitBody;
        private Action<LineHit> BodyEmitter => emitBody ??= EmitBody;

        // Explanations, source-range callbacks and per-line state can observe otherwise ineligible hits.
        private ulong LiteralRootsToVisit(MatchSource source, ulong sourceRoots) =>
            explain || source == MatchSource.Body && (occurrenceAllowed is not null || perLine is not null)
                ? ulong.MaxValue : sourceRoots & activeRoots;

        private ulong RecordWord(int id, MatchSource source, ulong sourceRoots, string block, int offset, int length, CancellationToken token)
        {
            var roots = owner.wordRoots[id] & sourceRoots & activeRoots;
            if (owner.wordLines?[id] is { } wordRange &&
                (source != MatchSource.Body || lineScope is null || !lineScope.Contains(wordRange, offset, length))) return 0;
            if (source == MatchSource.Body && lineScope is not null)
            {
                roots = lineScope.Filter(roots, offset, length);
                if (perLine is not null)
                {
                    var line = lineScope.LineAt(offset);
                    perLine.MoveTo(line, BodyEmitter, token, !invalidUtf16);
                    var scoped = roots & perLine.Roots;
                    if (scoped != 0 && (line < perLine.CurrentLine || !lineScope.IsTextOnOneLine(block, offset, length)))
                        roots &= ~scoped;
                    else if (scoped != 0)
                        perLine.Record(id, scoped, BodyEmitter, token);
                }
                scopedBody![id] |= roots & ~owner.lineByLineRoots;
            }
            else found[id] |= source;
            var positive = owner.positiveRoots[id] & roots;
            if (source != MatchSource.Body || near is null) return positive;
            foreach (var link in owner.nearLinks[id])
            {
                var pair = owner.nearPairs[link.Pair];
                if ((pair.Root & roots) == 0 || !near.HasPartner(link, pair, offset, length, token)) continue;
                if ((pair.Root & owner.lineByLineRoots) == 0) nearMatched![link.Pair] = true;
                else perLine!.RecordPair(link.Pair, pair.Root, BodyEmitter, token);
                if (pair.Positive) positive |= pair.Root;
            }
            return positive;
        }

        private RuleFacts Facts(int index) => new(found, scopedBody, 1UL << index, owner.rootSources[index], nearMatched,
            FirstLine: initialLine, LastLine: lineScope?.LastObserved ?? 0);

        private MatchDecision Decision(RuleNode root, int index, bool complete)
        {
            if (perLine is not null && (perLine.Roots & (1UL << index)) != 0)
                return perLine.Decision(index, complete);
            if (lineScope is not null && owner.bodyLines[index] is { } range && lineScope.LastObserved < range.First)
                return complete ? MatchDecision.NotMatched : MatchDecision.Undetermined;
            return root.Decide(Facts(index), complete);
        }

        public void ProcessMetadata(MetadataText? metadata, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!owner.UsesMetadata) return;
            if (metadata is null || metadata.FileName is null || metadata.FolderPath is null ||
                metadata.FileName.Length > 32767 || metadata.FolderPath.Length > 32767 ||
                metadata.FileName.Contains('\0') || metadata.FolderPath.Contains('\0'))
                throw new ArgumentException("请提供有效的文件名和所在位置。", nameof(metadata));
            if (owner.fileNameRoots != 0)
                Process(metadata.FileName, 0, metadata.FileName.Length, cancellationToken, true, MatchSource.FileName, finalBlock: true);
            if (owner.folderPathRoots != 0)
                Process(metadata.FolderPath, 0, metadata.FolderPath.Length, cancellationToken, true, MatchSource.FolderPath, finalBlock: true);
        }

        public int Process(string block, long baseOffset, int starts, CancellationToken cancellationToken, bool completeEnd = false,
            MatchSource source = MatchSource.Body, bool finalBlock = false)
        {
            var scope = source == MatchSource.Body ? lineScope : null;
            scope?.Prepare(block, cancellationToken);
            if (source == MatchSource.Body && patternWindow is not null)
            {
#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
                if (owner.usePatternPrefilter) patternWindow.Begin(block, visualPreviousCr);
                else
#endif
                    patternWindow.Prepare(block, visualPreviousCr, cancellationToken);
            }
            if (source == MatchSource.Body && legacyWindows is not null)
            {
                legacyByteSeams?.Prepare(block.AsSpan(), baseOffset, cancellationToken);
                foreach (var windows in legacyWindows.Values) windows.Prepare(block, baseOffset, starts, cancellationToken, legacyByteSeams);
            }
            var proximity = source == MatchSource.Body ? near : null;
            proximity?.Prepare(block, baseOffset, completeEnd, scope);
            if (scope is not null) { lineBlockOffset = baseOffset; lineBlock = block; }
            if (owner.fuzzyPatterns.Length != 0)
                starts = ProcessHybrid(block, baseOffset, starts, cancellationToken, completeEnd, source, finalBlock);
            else ProcessLiteral(block, baseOffset, starts, cancellationToken, completeEnd, source);
            proximity?.Advance(starts);
            if (source == MatchSource.Body && patternWindow is not null && starts != 0) visualPreviousCr = block[starts - 1] == '\r';
            if (source == MatchSource.Body && legacyWindows is not null)
            {
                foreach (var windows in legacyWindows.Values) windows.Advance(block, baseOffset, starts);
                legacyByteSeams?.Advance(block.AsSpan(0, starts), cancellationToken);
            }
            scope?.Advance(block, starts);
            if (scope is not null) perLine?.MoveTo(scope.LastClosed + 1, BodyEmitter, cancellationToken, !invalidUtf16);
            return starts;
        }

        private void ProcessLiteral(string block, long baseOffset, int starts, CancellationToken cancellationToken, bool completeEnd,
            MatchSource source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (starts == 0)
                return;
            var sourceRoots = source switch
            {
                MatchSource.FileName => owner.fileNameRoots,
                MatchSource.FolderPath => owner.folderPathRoots,
                _ => ulong.MaxValue
            };
            // Merge each literal's next hit instead of retaining every match in a large block.
            var queue = new PriorityQueue<(int WordId, int Offset), (int Offset, int Length, int WordId)>();
            var candidateWords = 0;
            ulong literalRoots = 0;
            if (!useWordGroups)
            {
                foreach (var id in owner.literalIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Enqueue(id, 0);
                }
            }
            else
            {
                literalRoots = LiteralRootsToVisit(source, sourceRoots);
                foreach (var group in owner.wordGroups) EnqueueGroup(group);
                // Dense blocks gain little from group filtering; keep the original path for the remaining content.
                if (source == MatchSource.Body && candidateWords >= (owner.words.Length + 1) / 2) useWordGroups = false;
            }
            foreach (var id in owner.patternIds)
                if ((owner.wordRoots[id] & sourceRoots & activeRoots) != 0)
                {
#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
                    if (owner.usePatternPrefilter && !MayMatchPattern(id, block, source, cancellationToken)) continue;
#endif
                    Enqueue(id, 0);
                }

            var groupOffset = -1;
            var groupLength = -1;
            ulong groupRoots = 0;
            var steps = 0;
            while (queue.TryDequeue(out var hit, out var priority))
            {
                if ((steps++ & 127) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                var length = priority.Length;
                if (hit.Offset != groupOffset || length != groupLength)
                {
                    FlushGroup();
                    groupOffset = hit.Offset;
                    groupLength = length;
                    groupRoots = 0;
                }
                var qualified = (!owner.hasWholeWords || !owner.wholeWords[hit.WordId] || IsWholeWord(block, baseOffset, hit.Offset, length, completeEnd)) &&
                    (source != MatchSource.Body || occurrenceAllowed?.Invoke(baseOffset + hit.Offset, length) != false);
                if (qualified)
                {
                    var roots = RecordWord(hit.WordId, source, sourceRoots, block, hit.Offset, length, cancellationToken);
                    groupRoots |= roots;
                    if (source == MatchSource.Body && roots != 0 && alternativeEvidence is not null)
                        RouteBody(new(baseOffset + hit.Offset, length, hit.WordId, roots, block, hit.Offset), cancellationToken);
                }
                // Moving by one preserves overlapping literal hits such as "ana" in "banana".
                Enqueue(hit.WordId, Advance(hit.WordId, hit.Offset, length, qualified, baseOffset, source));
            }
            FlushGroup();
            if (source == MatchSource.Body && owner.hasWholeWords)
            {
                if (starts >= 2) { beforeLast = block[starts - 2]; last = block[starts - 1]; precedingCharacters = 2; }
                else { beforeLast = last; last = block[0]; precedingCharacters = Math.Min(2, precedingCharacters + 1); }
            }

            void EnqueueGroup(WordGroup group)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((group.Roots & literalRoots) == 0 ||
                    group.Values is not null && block.AsSpan().IndexOfAny(group.Values) < 0) return;
                candidateWords += group.Ids.Length;
                foreach (var id in group.Ids)
                    if ((owner.wordRoots[id] & literalRoots) != 0) Enqueue(id, 0);
                foreach (var child in group.Children) EnqueueGroup(child);
            }

            void FlushGroup()
            {
                if (groupRoots == 0) return;
                if (source == MatchSource.Body) RouteBody(new(baseOffset + groupOffset, groupLength, -1, groupRoots, block, groupOffset), cancellationToken);
                else EmitMetadata(source, groupOffset, groupLength, groupRoots, block);
            }

            void Enqueue(int id, int start)
            {
                var (index, length) = Find(id, block, start, starts, baseOffset, source, cancellationToken);
                if (index >= 0) queue.Enqueue((id, index), (index, length, id));
            }
        }

#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
        private bool MayMatchPattern(int id, string block, MatchSource source, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (owner.visualPatterns[id] is not null && source != MatchSource.Body) return false;
            var required = owner.visualPatterns[id]?.RequiredLiteral ?? owner.legacyPatterns[id]?.RequiredLiteral;
            // The whole original window includes lookahead. A literal
            // without a newline cannot be created by folding CRLF into
            // one separator. Absence proves zero spans for this leaf,
            // never a verdict about the surrounding rule or source.
            return required is null || block.Contains(required, StringComparison.Ordinal);
        }
#endif

        private (int Offset, int Length) Find(int id, string block, int start, int starts, long baseOffset,
            MatchSource source, CancellationToken token)
        {
            if (start >= starts) return (-1, 0);
            if (owner.visualPatterns[id] is { } visual)
            {
                if (source != MatchSource.Body) return (-1, 0);
                return FindVisual(id, visual, block, start, starts, baseOffset, token);
            }
            if (owner.legacyPatterns[id] is { } pattern)
            {
                if (source == MatchSource.Body && patternEnds?.TryGetValue(id, out var end) == true && end > baseOffset)
                    start = Math.Max(start, checked((int)(end - baseOffset)));
                var windows = source == MatchSource.Body && pattern.LineLength is { } length ? legacyWindows![length] : null;
                return pattern.Find(block, start, starts, token, windows);
            }
            var index = block.IndexOf(owner.words[id], start, owner.comparisons[id]);
            return index >= 0 && index < starts ? (index, owner.words[id].Length) : (-1, 0);
        }

        private int Advance(int id, int offset, int length, bool qualified, long baseOffset, MatchSource source)
        {
            if (!qualified || owner.legacyPatterns[id] is null && owner.visualPatterns[id] is null) return offset + 1;
            var end = offset + length;
            if (source == MatchSource.Body) (patternEnds ??= [])[id] = checked(baseOffset + end);
            return end;
        }

        private (int Offset, int Length) FindVisual(int id, VisualMatcher visual, string block, int start, int starts,
            long baseOffset, CancellationToken token)
        {
            if (patternEnds?.TryGetValue(id, out var end) == true && end > baseOffset)
                start = Math.Max(start, checked((int)(end - baseOffset)));
#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
            if (owner.usePatternPrefilter && start < starts) patternWindow!.EnsurePrepared(token);
#endif
            var roots = owner.wordRoots[id] & activeRoots;
            while (start < starts)
            {
                token.ThrowIfCancellationRequested();
                var hit = visual.Find(patternWindow!, start, block.Length);
                if (hit.Offset < 0 || hit.Offset >= starts) break;
                if (Allowed(hit.Offset, hit.Length)) return hit;
                if (hit.Length > 1 && Allowed(hit.Offset, 1))
                {
                    // A greedy match can hit a field or line boundary. Retest the same start inside it.
                    var low = 1; var high = hit.Length;
                    while (high - low > 1)
                    {
                        var middle = low + (high - low) / 2;
                        if (Allowed(hit.Offset, middle)) low = middle;
                        else high = middle;
                    }
                    var clipped = visual.Find(patternWindow!, hit.Offset, hit.Offset + low);
                    if (clipped.Offset == hit.Offset && Allowed(clipped.Offset, clipped.Length)) return clipped;
                }
                start = hit.Offset + 1;
            }
            return (-1, 0);

            bool Allowed(int offset, int length) => occurrenceAllowed?.Invoke(baseOffset + offset, length) != false &&
                (lineScope is null || (lineScope.Filter(roots, offset, length) != 0 &&
                    (owner.wordLines?[id] is not { } range || lineScope.Contains(range, offset, length)) &&
                    ((roots & owner.lineByLineRoots) == 0 || lineScope.IsTextOnOneLine(block, offset, length))));
        }

        private sealed class HybridSource
        {
            internal readonly PriorityQueue<FuzzyTextHit, (long Offset, int Length, int WordId)> Pending = new();
            internal readonly FuzzyTextScanner Scanner;
            internal HybridSource(CompiledFuzzyText[] patterns, Func<long, int, bool>? allowed, Func<int, long, int, bool>? scoped = null) =>
                Scanner = new(patterns, allowed, hit => Pending.Enqueue(hit, (hit.Offset, hit.Length, hit.WordId)), scoped);
        }

        private int ProcessHybrid(string block, long baseOffset, int starts, CancellationToken token, bool completeEnd,
            MatchSource source, bool finalBlock)
        {
            token.ThrowIfCancellationRequested();
            var sourceRoots = source switch { MatchSource.FileName => owner.fileNameRoots, MatchSource.FolderPath => owner.folderPathRoots, _ => ulong.MaxValue };
            var patterns = owner.fuzzyPatterns.Where(pattern => (owner.wordRoots[pattern.WordId] & sourceRoots & activeRoots) != 0 &&
                (source == MatchSource.Body || owner.wordLines?[pattern.WordId] is null)).ToArray();
            if (patterns.Length == 0) { ProcessLiteral(block, baseOffset, starts, token, completeEnd, source); return starts; }
            // Source cursors are independent: names/folders must never consume the body's spans.
            var context = source == MatchSource.Body
                ? bodyHybrid ??= new(patterns, occurrenceAllowed, lineScope is null ? null : AllowsScopedFuzzy)
                : new HybridSource(patterns, null);
            var scanner = context.Scanner;
            var frontier = checked(baseOffset + starts);
            var end = checked(baseOffset + block.Length);
            var target = finalBlock ? end : Math.Min(end, checked(frontier + owner.fuzzyHorizon));
            if (scanner.ReadOffset < baseOffset || scanner.ReadOffset > end)
                throw new InvalidOperationException("近似文字读取窗口不一致。");
            var literals = new PriorityQueue<(int WordId, int Offset), (int Offset, int Length, int WordId)>();
            ulong literalRoots = 0;
            if (!useWordGroups) foreach (var id in owner.literalIds) Enqueue(id, 0);
            else
            {
                literalRoots = LiteralRootsToVisit(source, sourceRoots);
                foreach (var group in owner.wordGroups) EnqueueGroup(group);
            }
            foreach (var id in owner.patternIds)
                if ((owner.wordRoots[id] & sourceRoots & activeRoots) != 0)
                {
#if SEARCHTOOL_PATTERN_PREFILTER_EXPERIMENT
                    if (owner.usePatternPrefilter && !MayMatchPattern(id, block, source, token)) continue;
#endif
                    Enqueue(id, 0);
                }
            Drain();
            while (scanner.ReadOffset < target)
            {
                var index = checked((int)(scanner.ReadOffset - baseOffset));
                var length = (int)Math.Min(256, target - scanner.ReadOffset);
                scanner.Append(block.AsSpan(index, length), scanner.ReadOffset, token);
                invalidUtf16 |= scanner.InvalidUtf16;
                Drain();
            }
            if (finalBlock)
            {
                scanner.Complete(completeEnd, token);
                invalidUtf16 |= scanner.InvalidUtf16;
                Drain();
            }
            var safe = Math.Min(frontier, scanner.Watermark);
            if (safe < baseOffset) throw new InvalidOperationException("近似文字尚未完成前一读取窗口。");
            var consumed = checked((int)(safe - baseOffset));
            if (source == MatchSource.Body && owner.hasWholeWords && consumed != 0)
            {
                if (consumed >= 2) { beforeLast = block[consumed - 2]; last = block[consumed - 1]; precedingCharacters = 2; }
                else { beforeLast = last; last = block[0]; precedingCharacters = Math.Min(2, precedingCharacters + 1); }
            }
            return consumed;

            void Enqueue(int id, int start)
            {
                if (start >= starts) return;
                token.ThrowIfCancellationRequested();
                var (offset, length) = Find(id, block, start, starts, baseOffset, source, token);
                if (offset >= 0) literals.Enqueue((id, offset), (offset, length, id));
            }

            void EnqueueGroup(WordGroup group)
            {
                token.ThrowIfCancellationRequested();
                if ((group.Roots & literalRoots) == 0 ||
                    group.Values is not null && block.AsSpan().IndexOfAny(group.Values) < 0) return;
                foreach (var id in group.Ids)
                    if ((owner.wordRoots[id] & literalRoots) != 0) Enqueue(id, 0);
                foreach (var child in group.Children) EnqueueGroup(child);
            }

            void Drain()
            {
                var watermark = Math.Min(frontier, scanner.Watermark);
                long groupOffset = -1; var groupLength = -1; ulong groupRoots = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var literalAvailable = literals.TryPeek(out var literal, out var nextLiteral);
                    var fuzzyAvailable = context.Pending.TryPeek(out _, out var fuzzyPriority);
                    var literalPriority = literalAvailable
                        ? (Offset: checked(baseOffset + literal.Offset), Length: nextLiteral.Length, WordId: literal.WordId)
                        : (Offset: long.MaxValue, Length: int.MaxValue, WordId: int.MaxValue);
                    var fuzzy = fuzzyAvailable && (!literalAvailable || fuzzyPriority.CompareTo(literalPriority) <= 0);
                    if (!fuzzy && !literalAvailable) break;
                    var offset = fuzzy ? fuzzyPriority.Offset : literalPriority.Offset;
                    if (offset >= watermark) break;
                    var length = fuzzy ? fuzzyPriority.Length : literalPriority.Length;
                    var id = fuzzy ? fuzzyPriority.WordId : literal.WordId;
                    if (offset != groupOffset || length != groupLength)
                    { Flush(); groupOffset = offset; groupLength = length; groupRoots = 0; }
                    var qualified = true;
                    if (fuzzy) context.Pending.Dequeue();
                    else
                    {
                        literals.Dequeue();
                        qualified = (!owner.wholeWords[id] || IsWholeWord(block, baseOffset, literal.Offset, length, completeEnd)) &&
                            (source != MatchSource.Body || occurrenceAllowed?.Invoke(offset, length) != false);
                        Enqueue(id, Advance(id, literal.Offset, length, qualified, baseOffset, source));
                    }
                    if (qualified)
                    {
                        var start = checked((int)(offset - baseOffset));
                        var roots = RecordWord(id, source, sourceRoots, block, start, length, token);
                        groupRoots |= roots;
                        if (source == MatchSource.Body && roots != 0 && alternativeEvidence is not null)
                            RouteBody(new(offset, length, id, roots, block, start), token);
                    }
                }
                Flush();

                void Flush()
                {
                    if (groupRoots == 0) return;
                    var start = checked((int)(groupOffset - baseOffset));
                    if (source == MatchSource.Body) RouteBody(new(groupOffset, groupLength, -1, groupRoots, block, start), token);
                    else EmitMetadata(source, start, groupLength, groupRoots, block);
                }
            }
        }

        private bool IsWholeWord(string block, long baseOffset, int start, int length, bool completeEnd)
        {
            if (baseOffset + start != 0)
            {
                var previous = start == 0 ? last : block[start - 1];
                if (char.IsLowSurrogate(previous) && start + precedingCharacters >= 2)
                {
                    var lead = start >= 2 ? block[start - 2] : start == 1 ? last : beforeLast;
                    if (char.IsHighSurrogate(lead))
                    {
                        if (WordCharacter(new Rune(lead, previous))) return false;
                    }
                    else if (WordCharacter(previous)) return false;
                }
                else if (WordCharacter(previous)) return false;
            }
            var end = start + length;
            if (end == block.Length) return completeEnd;
            var next = block[end];
            return char.IsHighSurrogate(next) && end + 1 < block.Length && char.IsLowSurrogate(block[end + 1])
                ? !WordCharacter(new Rune(next, block[end + 1])) : !WordCharacter(next);
        }

        private static bool WordCharacter(Rune value) => UnicodeWordCharacters.IsWord(value);
        private static bool WordCharacter(char value) => UnicodeWordCharacters.IsWord(value);

        private bool AllowsScopedFuzzy(int id, long offset, int length)
        {
            var roots = owner.wordRoots[id] & (owner.scopedRoots | owner.lineByLineRoots | owner.nestedLineRoots) & activeRoots;
            if (roots == 0) return true;
            var start = checked((int)(offset - lineBlockOffset));
            return lineScope!.Filter(roots, start, length) != 0 &&
                (owner.wordLines?[id] is not { } range || lineScope.Contains(range, start, length)) &&
                ((roots & owner.lineByLineRoots) == 0 || lineScope.IsTextOnOneLine(lineBlock, start, length));
        }

        private void RouteBody(LineHit hit, CancellationToken token)
        {
            if (perLine is null) EmitBody(hit);
            else perLine.Route(hit, BodyEmitter, token);
        }

        private void EmitBody(LineHit hit)
        {
            if (hit.WordId >= 0)
            {
                alternativeEvidence!(hit.Offset, hit.Length, hit.WordId, hit.Roots, hit.Block, hit.Start);
                return;
            }
            navigation?.Observe(hit.Offset, hit.Length, hit.Roots, hit.Block, hit.Start);
            count = checked(count + 1);
            List<int>? indexes = evidence.Count < maxEvidence && (hit.Roots & evidenceRoots) != 0 ? [] : null;
            var remaining = hit.Roots;
            while (remaining != 0)
            {
                var index = System.Numerics.BitOperations.TrailingZeroCount(remaining);
                ruleCounts[index] = checked(ruleCounts[index] + 1);
                if ((evidenceRoots & (1UL << index)) != 0) indexes?.Add(index);
                remaining &= remaining - 1;
            }
            if (indexes is not null)
                evidence.Add(new(hit.Offset, hit.Length, hit.Block.Substring(hit.Start, hit.Length)) { RuleIndexes = indexes.ToArray() });
        }

        private void EmitMetadata(MatchSource source, int start, int length, ulong roots, string block)
        {
            roots &= evidenceRoots;
            if (roots != 0) metadataSources |= source;
            if (roots == 0 || metadataEvidence!.Count >= maxEvidence) return;
            var indexes = new List<int>();
            while (roots != 0)
            {
                indexes.Add(System.Numerics.BitOperations.TrailingZeroCount(roots));
                roots &= roots - 1;
            }
            metadataEvidence.Add(new(source, start, length, block.Substring(start, length)) { RuleIndexes = indexes.ToArray() });
        }

        public void CopyStableDecisions(Span<MatchDecision> decisions)
        {
            for (var index = 0; index < owner.roots.Length; index++)
                decisions[index] = (activeRoots & (1UL << index)) == 0
                    ? MatchDecision.NotMatched
                    : Decision(owner.roots[index], index, complete: false);
        }

#if SEARCHTOOL_RUST_LITERAL_EXPERIMENT
        internal void ImportNativeLiteral(NativeLiteralResult result)
        {
            if (owner.roots.Length != 1 || activeRoots != 1 || count != 0 || evidence.Count != 0 ||
                result.Flags.Length != found.Length || result.Evidence.Length > maxEvidence)
                throw new InvalidOperationException("Native literal result cannot be imported into this scan.");
            for (int i = 0; i < found.Length; i++)
                found[i] = result.Flags[i] ? MatchSource.Body : MatchSource.None;
            count = ruleCounts[0] = result.Count;
            evidence.AddRange(result.Evidence);
        }
#endif
        public MatchEvaluation Finish(bool complete, CancellationToken token)
        {
            complete &= !invalidUtf16;
            if (perLine is not null && lineScope!.LastObserved >= perLine.CurrentLine)
                perLine.FinishTail(complete, BodyEmitter, token);
            var rules = owner.roots.Select((root, index) => (activeRoots & (1UL << index)) == 0
                ? new RuleEvaluation(MatchDecision.NotMatched, 0, true)
                : new RuleEvaluation(Decision(root, index, complete), ruleCounts[index], complete)).ToArray();
            var decision = owner.requireAll ? MatchDecision.Matched : MatchDecision.NotMatched;
            foreach (var rule in rules)
            {
                if (owner.requireAll && rule.Decision == MatchDecision.NotMatched || !owner.requireAll && rule.Decision == MatchDecision.Matched)
                { decision = rule.Decision; break; }
                if (rule.Decision == MatchDecision.Undetermined) decision = MatchDecision.Undetermined;
            }
            return new(decision, count, evidence.ToArray(), activeRoots == 0 || complete)
            {
                Rules = rules,
                Explanations = explain ? owner.roots.Select((root, index) =>
                    (perLine?.Explain(index) ?? root.Explain(Facts(index), complete)) with { Decision = rules[index].Decision }).ToArray() : [],
                MetadataSources = metadataSources,
                MetadataOccurrences = metadataEvidence?.ToArray() ?? []
            };
        }

        public void Dispose() => perLine?.Dispose();
    }

    private sealed record RuleNode(ConditionKind Kind, int[] WordIds, RuleNode[] Children, bool RequireAll, int NearPair = -1,
        BodyLineRange? Lines = null)
    {
        private bool Leaf => Kind is ConditionKind.Words or ConditionKind.FuzzyText or ConditionKind.LegacyWordPattern or ConditionKind.Near or ConditionKind.VisualPattern;
        public ConditionEvaluation Explain(RuleFacts facts, bool complete)
        {
            var decision = Decide(facts, complete);
            if (Kind == ConditionKind.Near && decision == MatchDecision.Matched)
                return new(decision, [MatchDecision.Matched, MatchDecision.Matched], []);
            if (Kind == ConditionKind.Near) facts = facts with { Allowed = MatchSource.Body };
            return new(decision,
                WordIds.Select(id => facts.Get(id) != 0 ? MatchDecision.Matched : complete ? MatchDecision.NotMatched : MatchDecision.Undetermined).ToArray(),
                Children.Select(child => child.Explain(facts, complete)).ToArray(),
                Leaf && facts.Allowed != MatchSource.Body ? WordIds.Select(facts.Get).ToArray() : null);
        }

        public MatchDecision Decide(RuleFacts facts, bool complete)
        {
            if (Kind == ConditionKind.LineRange)
            {
                var range = Lines!;
                if (range.Last < range.First) return MatchDecision.NotMatched;
                if (!Intersects(range, facts.FirstLine, facts.LastLine))
                    return complete || facts.PerLine ? MatchDecision.NotMatched : MatchDecision.Undetermined;
                return Children[0].Decide(facts, complete);
            }
            if (Kind == ConditionKind.Near)
                return facts.NearMatches?[NearPair] == true ? MatchDecision.Matched : complete ? MatchDecision.NotMatched : MatchDecision.Undetermined;
            if (Kind == ConditionKind.Not)
                return Children[0].Decide(facts, complete) switch
                {
                    MatchDecision.Matched => MatchDecision.NotMatched,
                    MatchDecision.NotMatched => MatchDecision.Matched,
                    _ => MatchDecision.Undetermined
                };

            var all = Kind == ConditionKind.All || (Kind == ConditionKind.Words && RequireAll);
            var unknown = false;
            var length = Leaf ? WordIds.Length : Children.Length;
            for (var i = 0; i < length; i++)
            {
                var decision = Leaf
                    ? facts.Get(WordIds[i]) != 0 ? MatchDecision.Matched : complete ? MatchDecision.NotMatched : MatchDecision.Undetermined
                    : Children[i].Decide(facts, complete);
                if (all && decision == MatchDecision.NotMatched)
                    return MatchDecision.NotMatched;
                if (!all && decision == MatchDecision.Matched)
                    return MatchDecision.Matched;
                unknown |= decision == MatchDecision.Undetermined;
            }
            return unknown ? MatchDecision.Undetermined : all ? MatchDecision.Matched : MatchDecision.NotMatched;
        }
    }

    private sealed class Compiler(CancellationToken cancellationToken, bool allowExpandedLegacy)
    {
        private const int MaxDepth = 64;
        private const int MaxNodes = 2048;
        private const int MaxUniqueWords = 1024;
        private const int MaxWordSlots = 4096;
        private const int MaxWordLength = 4096;
        private const int MaxWordCharacters = 1048576;
        private readonly Dictionary<(bool Case, bool Whole, bool Pattern, BodyLineRange? Lines, int? LegacyLineLength), Dictionary<string, int>> literalIds = [];
        private int nodes;
        private int wordSlots;
        private int wordCharacters;
        private int fuzzyLeaves, fuzzyScalars, expandedLegacyLeaves, expandedLegacyScalars, patternCount;
        private int visualLeaves;
        private readonly Dictionary<(int Edits, int? LegacyProfile, bool MatchCase, bool WholeWords, BodyLineRange? Lines, BodyLineRange? Nested, bool PerLine), Dictionary<string, int>> fuzzyIds = [];
        private readonly Dictionary<(PatternDefinition Definition, bool MatchCase, BodyLineRange? Lines, BodyLineRange? Nested, bool PerLine), int> visualIds = [];
        public List<string> Words { get; } = [];
        public List<ulong> PositiveRoots { get; } = [];
        public List<ulong> WordRoots { get; } = [];
        public List<StringComparison> Comparisons { get; } = [];
        public List<bool> WholeWords { get; } = [];
        public List<CompiledFuzzyText?> FuzzyWords { get; } = [];
        public List<LegacyWordPattern?> LegacyPatterns { get; } = [];
        public List<VisualMatcher?> VisualPatterns { get; } = [];
        public List<NearPair> NearPairs { get; } = [];
        public List<BodyLineRange?> WordLines { get; } = [];
        public List<BodyLineRange?> WordBodyLines { get; } = [];
        public List<bool> WordPerLine { get; } = [];
        public ulong NestedLineRoots { get; private set; }
        public SortedSet<long> LineBoundaries { get; } = [];

        public RuleNode Visit(Condition condition, int depth, bool negated, bool matchCase, int ruleIndex, BodyLineRange? bodyLines,
            bool perLine, BodyLineRange? nested = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(condition);
            if (depth > MaxDepth || ++nodes > MaxNodes)
                throw new ArgumentException("条件组合过多，请简化查找条件。", nameof(condition));
            if (depth > 1 && (condition.BodyLines is not null || condition.BodyLineByLine))
                throw new ArgumentException("请在整组正文条件上设置逐行判断或行范围。", nameof(condition));
            if (condition.Kind != ConditionKind.Near && (condition.MaximumGap is not null || condition.SeparateNearTerms))
                throw new ArgumentException("距离只能用于词距条件。", nameof(condition));
            if (condition.Kind != ConditionKind.LegacyWordPattern && condition.LegacyLineLength is not null)
                throw new ArgumentException("旧版长行设置只能用于词内可变文字。", nameof(condition));
            if (condition.Kind == ConditionKind.VisualPattern)
                return AddVisual(condition, matchCase, ruleIndex, negated, bodyLines, nested, perLine);
            if (condition.VisualPattern is not null)
                throw new ArgumentException("样式只能用于可视样式条件。", nameof(condition));
            if (condition.Kind == ConditionKind.LineRange)
            {
                if (condition.LineRange is not { First: >= 1 } lines || lines.Last < lines.First || condition.Children is not [var child] ||
                    condition.Words is { Length: > 0 } || condition.WholeWords || condition.RequireAll || condition.FuzzyText is not null)
                    throw new ArgumentException("请为限定正文行的分支填写有效范围和一组条件。", nameof(condition));
                var effective = Intersect(nested ?? bodyLines, lines);
                NestedLineRoots |= 1UL << ruleIndex;
                AddBoundaries(LineBoundaries, effective);
                return new(condition.Kind, [], [Visit(child, depth + 1, negated, matchCase, ruleIndex, bodyLines, perLine, effective)],
                    false, Lines: effective);
            }
            if (condition.LineRange is not null)
                throw new ArgumentException("分支行范围只能用于行范围条件。", nameof(condition));
            if (condition.Kind == ConditionKind.FuzzyText)
            {
                if (condition.FuzzyText is null || condition.Words is { Length: > 0 } || condition.Children is { Length: > 0 } || condition.RequireAll)
                    throw new ArgumentException("请为近似文字填写一段有效文字。", nameof(condition));
                if (condition.FuzzyText.LegacyLikeProfile is not null && condition.WholeWords)
                    throw new ArgumentException("旧版相似文字使用自己的词边界。", nameof(condition));
                var validated = CompiledFuzzyText.Validate(condition.FuzzyText);
                if (wordSlots == MaxWordSlots)
                    throw new ArgumentException("近似文字条件过多，请拆分使用。", nameof(condition));
                wordSlots++;
                wordCharacters += condition.FuzzyText.Text.Length;
                if (wordCharacters > MaxWordCharacters) throw new ArgumentException("查找词的总长度过大，请减少词条。", nameof(condition));
                var key = (condition.FuzzyText.MaxEdits, condition.FuzzyText.LegacyLikeProfile, matchCase, condition.WholeWords, bodyLines, nested, perLine);
                if (!fuzzyIds.TryGetValue(key, out var ids)) fuzzyIds.Add(key, ids = new(matchCase || condition.FuzzyText.LegacyLikeProfile is not null ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase));
                if (!ids.TryGetValue(condition.FuzzyText.Text, out var id))
                {
                    if (allowExpandedLegacy && condition.FuzzyText.LegacyLikeProfile is not null)
                    {
                        if (++expandedLegacyLeaves > 512 || (expandedLegacyScalars += validated.Count) > 32768)
                            throw new FuzzyCapacityExceededException();
                    }
                    else if (++fuzzyLeaves > 64 || (fuzzyScalars += validated.Count) > 4096)
                        throw new FuzzyCapacityExceededException();
                    if (Words.Count == MaxUniqueWords) throw new ArgumentException("不同的查找词太多，请拆分使用。", nameof(condition));
                    id = Words.Count; ids.Add(condition.FuzzyText.Text, id);
                    Words.Add(condition.FuzzyText.Text); PositiveRoots.Add(0); WordRoots.Add(0);
                    Comparisons.Add(matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase); WholeWords.Add(condition.WholeWords);
                    FuzzyWords.Add(new(id, validated.Scalars, condition.FuzzyText, matchCase, condition.WholeWords));
                    LegacyPatterns.Add(null);
                    VisualPatterns.Add(null);
                    WordLines.Add(nested);
                    WordBodyLines.Add(bodyLines); WordPerLine.Add(perLine);
                }
                WordRoots[id] |= 1UL << ruleIndex;
                if (!negated) PositiveRoots[id] |= 1UL << ruleIndex;
                return new(condition.Kind, [id], [], false);
            }
            if (condition.Kind is ConditionKind.Words or ConditionKind.LegacyWordPattern or ConditionKind.Near)
            {
                if (condition.Words is not { Length: > 0 } literals || condition.Children is { Length: > 0 } || condition.FuzzyText is not null)
                    throw new ArgumentException("请在条件中填写至少一个查找词。", nameof(condition));
                var pattern = condition.Kind == ConditionKind.LegacyWordPattern;
                var near = condition.Kind == ConditionKind.Near;
                if (near && (literals.Length != 2 || condition.RequireAll || condition.MaximumGap is not (>= 0 and <= 32768) ||
                    NearPairs.Count >= 128 || literals.Any(word => word is null || word.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)))
                    throw new ArgumentException("词距需要两段单行文字和有效的距离。", nameof(condition));
                if (pattern && (literals.Length != 1 || condition.RequireAll || condition.WholeWords))
                    throw new ArgumentException("词内可变文字条件无效。", nameof(condition));
                if (literals.Length > MaxWordSlots - wordSlots)
                    throw new ArgumentException("查找词太多，请拆分使用。", nameof(condition));
                wordSlots += literals.Length;
                var ids = new int[literals.Length];
                var key = (matchCase, condition.WholeWords, pattern, nested, condition.LegacyLineLength);
                if (!literalIds.TryGetValue(key, out var wordIds))
                    literalIds.Add(key, wordIds = new(matchCase ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase));
                for (var index = 0; index < literals.Length; index++)
                {
                    if ((index & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var literal = literals[index];
                    if (string.IsNullOrEmpty(literal) || literal.Length > MaxWordLength)
                        throw new ArgumentException($"查找词不能为空，单个词最多{MaxWordLength}个字符。", nameof(condition));
                    wordCharacters += literal.Length;
                    if (wordCharacters > MaxWordCharacters)
                        throw new ArgumentException("查找词的总长度过大，请减少词条。", nameof(condition));
                    if (!wordIds.TryGetValue(literal, out var id))
                    {
                        if (Words.Count == MaxUniqueWords)
                            throw new ArgumentException("不同的查找词太多，请拆分使用。", nameof(condition));
                        if (pattern && ++patternCount > 128)
                            throw new ArgumentException("词内可变文字样式过多，请拆分使用。", nameof(condition));
                        id = Words.Count;
                        wordIds.Add(literal, id);
                        Words.Add(literal);
                        PositiveRoots.Add(0);
                        WordRoots.Add(0); FuzzyWords.Add(null);
                        LegacyPatterns.Add(pattern ? new LegacyWordPattern(literal, matchCase, condition.LegacyLineLength) : null);
                        VisualPatterns.Add(null);
                        WordLines.Add(nested);
                        WordBodyLines.Add(null); WordPerLine.Add(false);
                        Comparisons.Add(matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
                        WholeWords.Add(condition.WholeWords);
                    }
                    if (!negated && !near) PositiveRoots[id] |= 1UL << ruleIndex;
                    WordRoots[id] |= 1UL << ruleIndex;
                    ids[index] = id;
                }
                if (!near) return new(condition.Kind, ids, [], condition.RequireAll);
                var pairIndex = NearPairs.Count;
                NearPairs.Add(new(ids[0], ids[1], condition.MaximumGap!.Value, ruleIndex, !negated, nested, condition.SeparateNearTerms));
                return new(condition.Kind, ids, [], false, pairIndex);
            }

            if (condition.Kind is not (ConditionKind.All or ConditionKind.Any or ConditionKind.Not) ||
                condition.Words is { Length: > 0 } || condition.RequireAll || condition.WholeWords ||
                condition.FuzzyText is not null ||
                condition.Children is not { Length: > 0 } children ||
                children.Length > MaxNodes || (condition.Kind == ConditionKind.Not && children.Length != 1))
                throw new ArgumentException("请为条件组添加有效条件；“不满足”组只能包含一个条件。", nameof(condition));
            var compiledChildren = new RuleNode[children.Length];
            for (var index = 0; index < children.Length; index++)
                compiledChildren[index] = Visit(children[index], depth + 1, negated ^ (condition.Kind == ConditionKind.Not),
                    matchCase, ruleIndex, bodyLines, perLine, nested);
            return new(condition.Kind, [], compiledChildren, false);
        }

        private RuleNode AddVisual(Condition condition, bool matchCase, int ruleIndex, bool negated,
            BodyLineRange? bodyLines, BodyLineRange? nested, bool perLine)
        {
            if (condition.VisualPattern is not { } definition || condition.Words is { Length: > 0 } ||
                condition.Children is { Length: > 0 } || condition.WholeWords || condition.RequireAll ||
                condition.FuzzyText is not null || condition.LineRange is not null)
                throw new ArgumentException("可视样式只能包含一组有效片段。", nameof(condition));
            if (++visualLeaves > 128 || ++wordSlots > MaxWordSlots)
                throw new ArgumentException("可视样式条件过多，请拆分使用。", nameof(condition));

            var key = (definition, matchCase, bodyLines, nested, perLine);
            if (!visualIds.TryGetValue(key, out var id))
            {
                if (visualIds.Count >= 32 || Words.Count == MaxUniqueWords)
                    throw new ArgumentException("不同的可视样式过多，请拆分使用。", nameof(condition));
                id = Words.Count;
                var matcher = new VisualMatcher(definition, matchCase);
                visualIds.Add(key, id);
                Words.Add("可视样式");
                PositiveRoots.Add(0);
                WordRoots.Add(0);
                Comparisons.Add(matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
                WholeWords.Add(false);
                FuzzyWords.Add(null);
                LegacyPatterns.Add(null);
                VisualPatterns.Add(matcher);
                WordLines.Add(nested);
                WordBodyLines.Add(bodyLines); WordPerLine.Add(perLine);
            }
            WordRoots[id] |= 1UL << ruleIndex;
            if (!negated) PositiveRoots[id] |= 1UL << ruleIndex;
            return new(condition.Kind, [id], [], false);
        }
    }
}
