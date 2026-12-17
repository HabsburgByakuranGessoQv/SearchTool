namespace Search.Engine;

public enum ConfiguredMatchTermKind { Literal, LegacyPattern, FuzzyText, VisualPattern }

// Slot is local to this compiled matcher, never a persistent report identity.
// Equivalent case-insensitive literals share the first configured spelling;
// the actual matched text remains the original body slice in the callback.
public sealed record ConfiguredMatchTerm(int Slot, string Text, ConfiguredMatchTermKind Kind,
    bool MatchCase, bool WholeWords, int? MaximumEdits, int? LegacyLikeProfile,
    string? VisualExpression, string? ReferenceCaseExpression, int? LegacyLineLength, BodyLineRange? Lines)
{
    public bool ScopeKnown { get; init; }
    public BodyLineRange? RootLines { get; init; }
    public bool PerLineScope { get; init; }
    public int? VisualMaximumWidth { get; init; }
}

public sealed partial class CompiledCondition
{
    private ConfiguredMatchTerm[]? reportTerms;

    // Optional reporting path. Default scan, navigation and alternative-group
    // callers are unchanged. Both streams are provisional until the caller
    // validates the returned evaluation and the exact source/layout identity.
    internal async Task<MatchEvaluation> EvaluateTermEvidenceAsync(TextReader reader,
        Action<long, int, ulong, string, int> observePosition,
        Action<long, int, ConfiguredMatchTerm, ulong, string, int> observeTerm,
        CancellationToken token, Func<bool>? completionProvider = null,
        Func<long, int, bool>? occurrenceAllowed = null, MetadataText? metadata = null,
        ulong activeRoots = ulong.MaxValue, TextLineBreaks lineBreaks = default,
        long initialLine = 1, bool isolatedLine = false)
    {
        ArgumentNullException.ThrowIfNull(observePosition); ArgumentNullException.ThrowIfNull(observeTerm);
        if (initialLine < 1) throw new ArgumentOutOfRangeException(nameof(initialLine));
        if (isolatedLine && (lineByLineRoots != 0 || UsesMetadata)) throw new InvalidOperationException("单行匹配条件无效。");
        var terms = DescribeTerms();
        var validRoots = roots.Length == 64 ? ulong.MaxValue : (1UL << roots.Length) - 1;
        var collector = new NavigationCollector(new(null, false, 1, IncludedRoots: validRoots), validRoots, observePosition);
        var result = await EvaluateCoreAsync(reader, true, 0, token, completionProvider, occurrenceAllowed, true, metadata,
            activeRoots, null, collector, (offset, length, slot, masks, block, start) =>
            {
                token.ThrowIfCancellationRequested();
                if ((uint)slot >= (uint)terms.Length) throw new InvalidDataException("报告条件归属无法确认。");
                observeTerm(offset, length, terms[slot], masks, block, start);
            }, lineBreaks, initialLine: initialLine, isolatedLine: isolatedLine).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return collector.Finish(result).Evaluation;
    }

    private ConfiguredMatchTerm[] DescribeTerms()
    {
        var cached = Volatile.Read(ref reportTerms);
        if (cached is not null) return cached;
        var fuzzy = fuzzyPatterns.ToDictionary(value => value.WordId);
        var created = Enumerable.Range(0, words.Length).Select(slot =>
        {
            fuzzy.TryGetValue(slot, out var nearText);
            var visual = visualPatterns[slot]?.Definition;
            var kind = visual is not null ? ConfiguredMatchTermKind.VisualPattern :
                nearText is not null ? ConfiguredMatchTermKind.FuzzyText :
                legacyPatterns[slot] is not null ? ConfiguredMatchTermKind.LegacyPattern : ConfiguredMatchTermKind.Literal;
            return new ConfiguredMatchTerm(slot, words[slot], kind, comparisons[slot] == StringComparison.Ordinal,
                wholeWords[slot], nearText?.MaxEdits, nearText?.LegacyLikeProfile, visual?.Expression,
                visual?.ReferenceCaseExpression, legacyPatterns[slot]?.LineLength, wordLines?[slot])
            {
                ScopeKnown = kind is ConfiguredMatchTermKind.FuzzyText or ConfiguredMatchTermKind.VisualPattern,
                RootLines = wordBodyLines[slot], PerLineScope = wordPerLine[slot], VisualMaximumWidth = visual?.MaximumWidth
            };
        }).ToArray();
        return Interlocked.CompareExchange(ref reportTerms, created, null) ?? created;
    }
}

