using System.Collections.ObjectModel;
using System.Text;
using Search.Contracts;

namespace Search.Application.Indexing;

internal sealed record IndexCandidateBudget(int MaximumDocuments = 100000, int MaximumPostings = 2000000,
    int MaximumTerms = 250000, long MaximumBytes = 128L * 1024 * 1024)
{
    internal void Validate()
    {
        if (MaximumDocuments is < 1 or > 1000000 || MaximumPostings is < 1 or > 16000000 ||
            MaximumTerms is < 1 or > 1000000 || MaximumBytes is < 1 or > 512L * 1024 * 1024)
            throw new ArgumentException("索引候选预算无效。");
    }
}
internal sealed record IndexEntryTerms(string EntryId, IndexTextProjection? Body, bool SourceComplete);
internal sealed record IndexCandidateEntry(string EntryId, bool BodyCovered);
internal sealed record IndexCandidateSelection(ReadOnlyCollection<IndexCandidateEntry> Entries, bool UsesProjection);

// One bit per immutable catalog ordinal. A null bitmap is the conservative
// all-sources fallback, not a negative result. No entry IDs are copied.
internal sealed class IndexCandidateMask
{
    private readonly ulong[]? words;
    internal IndexCandidateMask(int count, ulong[]? words)
    {
        if (count < 0 || words is not null && words.Length != (count + 63) / 64)
            throw new ArgumentException("索引候选位图范围无效。");
        Count = count; this.words = words;
    }
    internal int Count { get; }
    internal bool UsesProjection => words is not null;
#if SEARCHTOOL_HYBRID_INDEX_POSTINGS_EXPERIMENT
    internal bool SameContents(IndexCandidateMask other) => Count == other.Count &&
        UsesProjection == other.UsesProjection && words.AsSpan().SequenceEqual(other.words);
#endif
    internal bool Contains(int ordinal)
    {
        if ((uint)ordinal >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(ordinal));
        return words is null || (words[ordinal >> 6] & (1UL << (ordinal & 63))) != 0;
    }
}

// This immutable table is a conservative filter for one recorded generation,
// never proof that a live source is unchanged or that a literal really matches.
// Every returned entry still needs the real matcher. Partial, unreadable,
// name-only and over-limit bodies are always retained for direct reading.
internal sealed class IndexCandidateTable
{
    private readonly IndexCandidateEntry[] entries;
    private readonly Dictionary<string, int[]> postings;
    private readonly ulong[] uncovered;
#if SEARCHTOOL_HYBRID_INDEX_POSTINGS_EXPERIMENT
    private readonly Dictionary<string, IndexPostingSet>? compactPostings;
    internal long PostingPayloadBytes { get; }
    internal int DensePostingCount { get; }
#endif
    private IndexCandidateTable(IndexCandidateEntry[] entries, Dictionary<string, int[]> postings, long bytes, CancellationToken token
#if SEARCHTOOL_HYBRID_INDEX_POSTINGS_EXPERIMENT
        , Dictionary<string, IndexPostingSet>? compactPostings = null
#endif
        )
    {
        this.entries = entries; this.postings = postings; AccountedBytes = bytes;
#if SEARCHTOOL_HYBRID_INDEX_POSTINGS_EXPERIMENT
        this.compactPostings = compactPostings;
        if (compactPostings is not null)
        {
            foreach (var set in compactPostings.Values)
            {
                token.ThrowIfCancellationRequested();
                PostingPayloadBytes += set.PayloadBytes;
                if (set.IsDense) DensePostingCount++;
            }
        }
        foreach (var set in postings.Values)
        {
            token.ThrowIfCancellationRequested();
            PostingPayloadBytes += (long)set.Length * sizeof(int);
        }
#endif
        uncovered = new ulong[(entries.Length + 63) / 64];
        for (var i = 0; i < entries.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (!entries[i].BodyCovered) uncovered[i >> 6] |= 1UL << (i & 63);
        }
        token.ThrowIfCancellationRequested();
    }
    internal int DocumentCount => entries.Length;
    internal int TermCount =>
#if SEARCHTOOL_HYBRID_INDEX_POSTINGS_EXPERIMENT
        (compactPostings?.Count ?? 0) +
#endif
        postings.Count;
    internal long AccountedBytes { get; }

    internal static IndexCandidateTable Build(IEnumerable<IndexEntryTerms> source, IndexCandidateBudget budget,
        CancellationToken token)
        => BuildCore(source, budget, token
#if SEARCHTOOL_HYBRID_INDEX_POSTINGS_EXPERIMENT
            , true
#endif
            );

#if SEARCHTOOL_HYBRID_INDEX_POSTINGS_EXPERIMENT
    internal static IndexCandidateTable BuildExperiment(IEnumerable<IndexEntryTerms> source, IndexCandidateBudget budget,
        CancellationToken token, bool useCompact) => BuildCore(source, budget, token, useCompact);
#endif

    private static IndexCandidateTable BuildCore(IEnumerable<IndexEntryTerms> source, IndexCandidateBudget budget,
        CancellationToken token
#if SEARCHTOOL_HYBRID_INDEX_POSTINGS_EXPERIMENT
        , bool useCompact
#endif
        )
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(budget); budget.Validate();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<IndexCandidateEntry>();
        var terms = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0; var postingCount = 0;
        foreach (var row in source)
        {
            token.ThrowIfCancellationRequested();
            if (row is null || row.EntryId is not { Length: 32 } ||
                !Guid.TryParseExact(row.EntryId, "N", out var id) || id.ToString("N") != row.EntryId || !ids.Add(row.EntryId))
                throw new ArgumentException("索引条目标识无效或重复。");
            if (rows.Count >= budget.MaximumDocuments) throw Limit();
            Charge(256L + row.EntryId.Length * 2L);
            var ordinal = rows.Count;
            var covered = row.SourceComplete && row.Body is { State: IndexTextReadState.Complete };
            rows.Add(new(row.EntryId, covered));
            if (!covered) continue;
            if (row.Body!.Terms.Count > 131072) throw new ArgumentException("索引文字项过多。");
            foreach (var term in row.Body.Terms)
            {
                if ((postingCount & 255) == 0) token.ThrowIfCancellationRequested();
                // Persistence readers must not be able to inject arbitrary
                // long terms or malformed scalar fragments into a table.
                if (term is not { Length: >= 2 and <= 4 } || !PreviewLayoutContract.WellFormed(term) ||
                    term.EnumerateRunes().Count() != 2) throw new ArgumentException("索引文字项无效。");
                if (!terms.TryGetValue(term, out var list))
                {
                    if (terms.Count >= budget.MaximumTerms) throw Limit();
                    Charge(160L + term.Length * 2L);
                    terms.Add(term, list = []);
                }
                if (list.Count != 0 && list[^1] == ordinal) continue;
                if (postingCount >= budget.MaximumPostings) throw Limit();
                Charge(24); postingCount++; list.Add(ordinal);
            }
        }
        token.ThrowIfCancellationRequested();
#if SEARCHTOOL_HYBRID_INDEX_POSTINGS_EXPERIMENT
        if (useCompact)
        {
            // Keep the original sparse payloads in their original dictionary.
            // Only dense terms carry extra immutable metadata.
            var compact = new Dictionary<string, IndexPostingSet>(StringComparer.OrdinalIgnoreCase);
            var sparse = new Dictionary<string, int[]>(terms.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in terms)
            {
                token.ThrowIfCancellationRequested();
                var posting = IndexPostingSet.Freeze(pair.Value, rows.Count, token);
                if (posting.IsDense) compact.Add(pair.Key, posting);
                else sparse.Add(pair.Key, posting.Sparse);
            }
            token.ThrowIfCancellationRequested();
            return new(rows.ToArray(), sparse, bytes, token, compact.Count == 0 ? null : compact);
        }
#endif
        var frozen = new Dictionary<string, int[]>(terms.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in terms)
        {
            if ((frozen.Count & 255) == 0) token.ThrowIfCancellationRequested();
            frozen.Add(pair.Key, pair.Value.ToArray());
        }
        token.ThrowIfCancellationRequested();
        return new(rows.ToArray(), frozen, bytes, token);

        void Charge(long amount)
        {
            if (amount > budget.MaximumBytes - bytes) throw Limit();
            bytes += amount;
        }
        static IOException Limit() => new("索引构建超过本次预算；新代次不能发布，原有效代次应保留。");
    }

    internal IndexCandidateSelection Select(IReadOnlyList<string> literals, bool requireAll, CancellationToken token)
    {
        var mask = SelectMask(literals, requireAll, token);
        if (!mask.UsesProjection)
            return new(Array.AsReadOnly(entries), false);
        // Compatibility for consumers that need actual entry objects. The
        // live query and scan planners use the compact ordinal mask directly.
        var result = new List<IndexCandidateEntry>();
        for (var ordinal = 0; ordinal < entries.Length; ordinal++)
        {
            if ((ordinal & 4095) == 0) token.ThrowIfCancellationRequested();
            if (mask.Contains(ordinal)) result.Add(entries[ordinal]);
        }
        token.ThrowIfCancellationRequested();
        return new(Array.AsReadOnly(result.ToArray()), true);
    }

    internal IndexCandidateMask SelectMask(IReadOnlyList<string> literals, bool requireAll, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(literals);
        token.ThrowIfCancellationRequested();
        if (literals.Count is < 1 or > 32) throw new ArgumentException("索引查询词数无效。");
        var words = literals.ToArray();
        var grams = words.Select(IndexTextAnalyzer.QueryTerms).ToArray();
        if (words.Sum(word => word.Length) > 8192) throw new ArgumentException("索引查询过长。");
        var supported = grams.Count(value => value is not null);
        if (supported == 0 || !requireAll && supported != words.Length)
        {
            token.ThrowIfCancellationRequested();
            return new(entries.Length, null);
        }
#if SEARCHTOOL_HYBRID_INDEX_POSTINGS_EXPERIMENT
        if (compactPostings is not null)
        {
            var sparseLists = new int[supported][];
            IndexPostingSet[]? mixed = null;
            var index = 0;
            foreach (var query in grams)
            {
                token.ThrowIfCancellationRequested();
                if (query is null) continue;
                int[]? sparse = null;
                IndexPostingSet dense = default;
                var best = int.MaxValue;
                foreach (var gram in query)
                {
                    // Preserve original tie order, not merely cardinality.
                    if (postings.TryGetValue(gram, out var found))
                    {
                        if (found.Length < best) { best = found.Length; sparse = found; }
                    }
                    else if (compactPostings.TryGetValue(gram, out var foundDense))
                    {
                        if (foundDense.Count < best) { best = foundDense.Count; sparse = null; dense = foundDense; }
                    }
                    else { sparse = []; break; }
                }
                if (sparse is not null) sparseLists[index] = sparse;
                else
                {
                    mixed ??= new IndexPostingSet[supported];
                    mixed[index] = dense;
                }
                index++;
            }
            if (mixed is null) return new(entries.Length, SelectOrdinals(sparseLists, requireAll, token));
            for (var i = 0; i < mixed.Length; i++)
                if (sparseLists[i] is { } values) mixed[i] = IndexPostingSet.FromSparse(values);
            return new(entries.Length, IndexPostingSet.Select(mixed, requireAll, uncovered, token));
        }
#endif
        var lists = new int[supported][];
        var listIndex = 0;
        foreach (var query in grams)
        {
            token.ThrowIfCancellationRequested();
            if (query is null) continue; // ALL can still use another necessary literal.
            int[]? rarest = null;
            foreach (var gram in query)
            {
                if (!postings.TryGetValue(gram, out var found)) { rarest = []; break; }
                if (rarest is null || found.Length < rarest.Length) rarest = found;
            }
            // Selecting the rarest pair reduces allocation and admits false
            // positives deliberately. It never replaces exact/prefix/whole-word
            // verification or implements NOT/NEAR/LIKE by dropping constraints.
            lists[listIndex++] = rarest!;
        }
        return new(entries.Length, SelectOrdinals(lists, requireAll, token));
    }

    private ulong[] SelectOrdinals(int[][] lists, bool requireAll, CancellationToken token)
    {
        var result = new ulong[uncovered.Length];
        if (!requireAll)
        {
            foreach (var list in lists) Mark(list, result, token);
        }
        else
        {
            // The AND of the same necessary postings is semantically
            // identical to the previous per-document counters. A shortest
            // first order and an empty intersection avoid redundant work.
            Array.Sort(lists, static (left, right) => left.Length.CompareTo(right.Length));
            Mark(lists[0], result, token);
            if (lists.Length > 1 && lists[0].Length != 0)
            {
                var scratch = new ulong[result.Length];
                for (var i = 1; i < lists.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (lists[i].Length == 0) { Array.Clear(result); break; }
                    Array.Clear(scratch);
                    Mark(lists[i], scratch, token);
                    ulong any = 0;
                    for (var word = 0; word < result.Length; word++)
                    {
                        if ((word & 255) == 0) token.ThrowIfCancellationRequested();
                        result[word] &= scratch[word];
                        any |= result[word];
                    }
                    if (any == 0) break;
                }
            }
        }
        for (var i = 0; i < result.Length; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            result[i] |= uncovered[i];
        }
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static void Mark(int[] ordinals, ulong[] mask, CancellationToken token)
    {
        // Poll by work performed, not by the ordinal value (sparse postings
        // may never contain an ordinal divisible by 4096).
        for (var i = 0; i < ordinals.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var ordinal = ordinals[i];
            mask[ordinal >> 6] |= 1UL << (ordinal & 63);
        }
    }
}

