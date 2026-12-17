using System.IO;

namespace Search.Application;

internal sealed record AlternativePosition(long Offset, int Length, AlternativeEvidence[] Evidence);
internal sealed record AlternativeAlignedHit(AlternativePosition? Raw, AlternativePosition? Display);

internal sealed class AlternativeWorkBudget(long remaining)
{
    internal bool TryConsume()
    {
        if (remaining <= 0) return false;
        remaining--; return true;
    }
}

internal static class AlternativeEvidenceAlignment
{
    private sealed class WordSequenceComparer : IEqualityComparer<int[]>
    {
        public bool Equals(int[]? left, int[]? right) => ReferenceEquals(left, right) ||
            left is not null && right is not null && left.AsSpan().SequenceEqual(right);
        public int GetHashCode(int[] words)
        {
            var hash = new HashCode();
            foreach (var word in words) hash.Add(word);
            return hash.ToHashCode();
        }
    }

    // A failed budget check returns no alignment. Callers must choose an explicit incomplete-result policy.
    internal static bool TryAlign(AlternativeEvidencePair pair, ulong selectedRoots, long maxComparisons,
        CancellationToken token, out AlternativeAlignedHit[] hits)
    {
        if (maxComparisons < 0) throw new ArgumentOutOfRangeException(nameof(maxComparisons));
        return TryAlign(pair, selectedRoots, new AlternativeWorkBudget(maxComparisons), token, out hits);
    }

    internal static bool TryAlign(AlternativeEvidencePair pair, ulong selectedRoots, AlternativeWorkBudget budget,
        CancellationToken token, out AlternativeAlignedHit[] hits)
    {
        ArgumentNullException.ThrowIfNull(pair); ArgumentNullException.ThrowIfNull(budget);
        if (selectedRoots == 0) throw new ArgumentOutOfRangeException(nameof(selectedRoots));
        token.ThrowIfCancellationRequested(); hits = [];
        var raw = Positions(pair.Raw, selectedRoots, token);
        var display = Positions(pair.Display, selectedRoots, token);
        if (raw.Length != 0 && display.Length != 0 &&
            (OneWord(raw, display, selectedRoots, token) || SameOrderedPairing(raw, display, selectedRoots, token)))
        {
            var matched = Math.Min(raw.Length, display.Length);
            // Ordered pairing does not perform the potentially quadratic graph search.
            var ordered = new AlternativeAlignedHit[checked(raw.Length + display.Length - matched)];
            var rawIndex = 0; var displayIndex = matched;
            for (var i = 0; i < ordered.Length; i++)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                var takeRaw = rawIndex < raw.Length && (displayIndex >= display.Length ||
                    raw[rawIndex].Offset < display[displayIndex].Offset ||
                    raw[rawIndex].Offset == display[displayIndex].Offset && raw[rawIndex].Length <= display[displayIndex].Length);
                if (takeRaw)
                {
                    ordered[i] = new(raw[rawIndex], rawIndex < matched ? display[rawIndex] : null);
                    rawIndex++;
                }
                else ordered[i] = new(null, display[displayIndex++]);
            }
            token.ThrowIfCancellationRequested();
            hits = ordered;
            return true;
        }
        if (raw.Length > 0 && display.Length > 0 && (raw.Length == 1 || display.Length == 1))
        {
            var firstRawByWord = new Dictionary<int, int>();
            for (var index = 0; index < raw.Length; index++)
                foreach (var evidence in raw[index].Evidence)
                {
                    token.ThrowIfCancellationRequested();
                    if ((evidence.Roots & selectedRoots) != 0) firstRawByWord.TryAdd(evidence.Word, index);
                }
            var singleRawMatch = -1; var singleDisplayMatch = -1;
            for (var index = 0; index < display.Length && singleRawMatch < 0; index++)
                foreach (var evidence in display[index].Evidence)
                {
                    token.ThrowIfCancellationRequested();
                    if ((evidence.Roots & selectedRoots) != 0 && firstRawByWord.TryGetValue(evidence.Word, out singleRawMatch))
                    { singleDisplayMatch = index; break; }
                    singleRawMatch = -1;
                }
            hits = new AlternativeAlignedHit[checked(raw.Length + display.Length - (singleDisplayMatch >= 0 ? 1 : 0))];
            var rawIndex = 0; var displayIndex = 0;
            for (var i = 0; i < hits.Length; i++)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                if (displayIndex == singleDisplayMatch) displayIndex++;
                var takeRaw = rawIndex < raw.Length && (displayIndex >= display.Length ||
                    raw[rawIndex].Offset < display[displayIndex].Offset ||
                    raw[rawIndex].Offset == display[displayIndex].Offset && raw[rawIndex].Length <= display[displayIndex].Length);
                if (takeRaw)
                {
                    hits[i] = new(raw[rawIndex], rawIndex == singleRawMatch ? display[singleDisplayMatch] : null);
                    rawIndex++;
                }
                else hits[i] = new(null, display[displayIndex++]);
            }
            token.ThrowIfCancellationRequested();
            return true;
        }
        if (TryDisjointWordGroups(raw, display, selectedRoots, token, out hits)) return true;
        if (TryIndependentOrderedGroups(raw, display, selectedRoots, token, out hits)) return true;
        var rawByWord = new Dictionary<int, List<int>>();
        var wordsAtPosition = new HashSet<int>();
        for (var r = 0; r < raw.Length; r++)
        {
            token.ThrowIfCancellationRequested();
            wordsAtPosition.Clear();
            foreach (var evidence in raw[r].Evidence)
            {
                token.ThrowIfCancellationRequested();
                if ((evidence.Roots & selectedRoots) == 0 || !wordsAtPosition.Add(evidence.Word)) continue;
                if (!rawByWord.TryGetValue(evidence.Word, out var indexes)) rawByWord[evidence.Word] = indexes = [];
                indexes.Add(r);
            }
        }
        var displayWordSet = new HashSet<int>();
        foreach (var position in display)
            foreach (var evidence in position.Evidence)
            {
                token.ThrowIfCancellationRequested();
                if ((evidence.Roots & selectedRoots) != 0) displayWordSet.Add(evidence.Word);
            }
        var matchableRaw = 0;
        foreach (var position in raw)
        {
            token.ThrowIfCancellationRequested();
            foreach (var evidence in position.Evidence)
            {
                token.ThrowIfCancellationRequested();
                if ((evidence.Roots & selectedRoots) == 0 || !displayWordSet.Contains(evidence.Word)) continue;
                matchableRaw++;
                break;
            }
        }
        var rawMatch = Enumerable.Repeat(-1, raw.Length).ToArray();
        var displayMatch = Enumerable.Repeat(-1, display.Length).ToArray();
        var previousRaw = new int[raw.Length]; var seenRaw = new int[raw.Length]; var seenDisplay = new int[display.Length];
        var queue = new Queue<int>();
        // Earlier candidates for a word are already visited in this augmenting search.
        var examinedByWord = new Dictionary<int, int>();
        var displayWords = new int[display.Length][];
        // A failed search cannot succeed with the same words until the matching changes.
        var failedWordSequences = new HashSet<int[]>(new WordSequenceComparer());
        int[] WordsAt(int index)
        {
            if (displayWords[index] is { } cached) return cached;
            wordsAtPosition.Clear();
            var orderedWords = new List<int>();
            foreach (var evidence in display[index].Evidence)
            {
                token.ThrowIfCancellationRequested();
                if ((evidence.Roots & selectedRoots) != 0 && wordsAtPosition.Add(evidence.Word))
                    orderedWords.Add(evidence.Word);
            }
            return displayWords[index] = orderedWords.ToArray();
        }
        long comparisons = 0;
        var matchedCount = 0;
        for (var start = 0; start < display.Length; start++)
        {
            token.ThrowIfCancellationRequested();
            // Positions without a word on the display side cannot be part of an augmenting path.
            if (matchedCount == matchableRaw) break;
            var startWords = WordsAt(start);
            if (failedWordSequences.Contains(startWords)) continue;
            var mark = start + 1; queue.Clear(); examinedByWord.Clear(); queue.Enqueue(start); seenDisplay[start] = mark;
            var free = -1;
            while (queue.Count != 0 && free < 0)
            {
                token.ThrowIfCancellationRequested();
                var d = queue.Dequeue();
                var words = WordsAt(d);
                foreach (var word in words)
                {
                    token.ThrowIfCancellationRequested();
                    if (!rawByWord.TryGetValue(word, out var candidates)) continue;
                    for (var candidate = examinedByWord.GetValueOrDefault(word); candidate < candidates.Count; candidate++)
                    {
                        if ((comparisons++ & 255) == 0) token.ThrowIfCancellationRequested();
                        if (!budget.TryConsume()) return false;
                        examinedByWord[word] = candidate + 1;
                        var r = candidates[candidate];
                        if (seenRaw[r] == mark) continue;
                        seenRaw[r] = mark; previousRaw[r] = d;
                        if (rawMatch[r] < 0) { free = r; break; }
                        var next = rawMatch[r];
                        if (seenDisplay[next] != mark) { seenDisplay[next] = mark; queue.Enqueue(next); }
                    }
                    if (free >= 0) break;
                }
            }
            if (free >= 0) { matchedCount++; failedWordSequences.Clear(); }
            else failedWordSequences.Add(startWords);
            while (free >= 0)
            {
                var d = previousRaw[free]; var prior = displayMatch[d];
                rawMatch[free] = d; displayMatch[d] = free; free = prior;
            }
        }
        token.ThrowIfCancellationRequested();
        var unpaired = 0;
        for (var index = 0; index < displayMatch.Length; index++)
        {
            if ((index & 255) == 0) token.ThrowIfCancellationRequested();
            if (displayMatch[index] < 0) unpaired++;
        }
        var result = new AlternativeAlignedHit[checked(raw.Length + unpaired)];
        var mergeRawIndex = 0; var mergeDisplayIndex = 0;
        for (var index = 0; index < result.Length; index++)
        {
            if ((index & 255) == 0) token.ThrowIfCancellationRequested();
            while (mergeDisplayIndex < display.Length && displayMatch[mergeDisplayIndex] >= 0)
            {
                if ((mergeDisplayIndex & 255) == 0) token.ThrowIfCancellationRequested();
                mergeDisplayIndex++;
            }
            var takeRaw = mergeRawIndex < raw.Length && (mergeDisplayIndex >= display.Length ||
                raw[mergeRawIndex].Offset < display[mergeDisplayIndex].Offset ||
                raw[mergeRawIndex].Offset == display[mergeDisplayIndex].Offset && raw[mergeRawIndex].Length <= display[mergeDisplayIndex].Length);
            if (takeRaw)
            {
                var matched = rawMatch[mergeRawIndex];
                result[index] = new(raw[mergeRawIndex++], matched < 0 ? null : display[matched]);
            }
            else result[index] = new(null, display[mergeDisplayIndex++]);
        }
        token.ThrowIfCancellationRequested();
        hits = result;
        return true;
    }

    private sealed class OrderedGroup
    {
        internal readonly Queue<int> Available = new();
        internal HashSet<int>? CommonWords;
    }

    // Words found on only one side cannot connect candidates. Within each remaining component, its
    // first shared display word must reach every raw position, or use the general matcher.
    private static bool TryIndependentOrderedGroups(AlternativePosition[] raw, AlternativePosition[] display, ulong roots,
        CancellationToken token, out AlternativeAlignedHit[] hits)
    {
        hits = [];
        var parents = new Dictionary<int, int>();
        var ranks = new Dictionary<int, int>();
        int Root(int word)
        {
            var root = word;
            while (parents[root] != root) root = parents[root];
            while (parents[word] != word)
            {
                var next = parents[word]; parents[word] = root; word = next;
            }
            return root;
        }
        var displayWords = new HashSet<int>();
        foreach (var position in display)
            foreach (var evidence in position.Evidence)
            {
                token.ThrowIfCancellationRequested();
                if ((evidence.Roots & roots) != 0) displayWords.Add(evidence.Word);
            }
        foreach (var position in raw)
            foreach (var evidence in position.Evidence)
            {
                token.ThrowIfCancellationRequested();
                if ((evidence.Roots & roots) != 0 && displayWords.Contains(evidence.Word) &&
                    parents.TryAdd(evidence.Word, evidence.Word)) ranks.Add(evidence.Word, 0);
            }
        foreach (var position in raw.Concat(display))
        {
            token.ThrowIfCancellationRequested();
            int? first = null;
            foreach (var evidence in position.Evidence)
            {
                if ((evidence.Roots & roots) == 0) continue;
                if (!parents.ContainsKey(evidence.Word)) continue;
                if (first is null) first = evidence.Word;
                else
                {
                    var left = Root(first.Value); var right = Root(evidence.Word);
                    if (left != right)
                    {
                        if (ranks[left] < ranks[right]) (left, right) = (right, left);
                        parents[right] = left;
                        if (ranks[left] == ranks[right]) ranks[left]++;
                    }
                }
            }
        }
        var groups = new Dictionary<int, OrderedGroup>();
        var words = new HashSet<int>();
        for (var i = 0; i < raw.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            words.Clear();
            foreach (var evidence in raw[i].Evidence)
                if ((evidence.Roots & roots) != 0 && parents.ContainsKey(evidence.Word)) words.Add(evidence.Word);
            if (words.Count == 0) continue;
            var key = Root(words.First());
            if (!groups.TryGetValue(key, out var group)) groups.Add(key, group = new());
            group.Available.Enqueue(i);
            if (group.CommonWords is null) group.CommonWords = new(words);
            else group.CommonWords.IntersectWith(words);
        }
        var matches = Enumerable.Repeat(-1, raw.Length).ToArray();
        var unmatched = new List<AlternativePosition>();
        for (var i = 0; i < display.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var firstRawWord = display[i].Evidence.Where(e => (e.Roots & roots) != 0)
                .Select(e => e.Word).FirstOrDefault(parents.ContainsKey, -1);
            if (firstRawWord < 0) { unmatched.Add(display[i]); continue; }
            if (!groups.TryGetValue(Root(firstRawWord), out var group)) { unmatched.Add(display[i]); continue; }
            if (!group.CommonWords!.Contains(firstRawWord)) return false;
            if (group.Available.TryDequeue(out var index)) matches[index] = i;
            else unmatched.Add(display[i]);
        }
        hits = new AlternativeAlignedHit[checked(raw.Length + unmatched.Count)];
        var rawIndex = 0; var displayIndex = 0;
        for (var i = 0; i < hits.Length; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            var takeRaw = rawIndex < raw.Length && (displayIndex >= unmatched.Count ||
                raw[rawIndex].Offset < unmatched[displayIndex].Offset ||
                raw[rawIndex].Offset == unmatched[displayIndex].Offset && raw[rawIndex].Length <= unmatched[displayIndex].Length);
            if (takeRaw)
            {
                hits[i] = new(raw[rawIndex], matches[rawIndex] < 0 ? null : display[matches[rawIndex]]);
                rawIndex++;
            }
            else hits[i] = new(null, unmatched[displayIndex++]);
        }
        token.ThrowIfCancellationRequested();
        return true;
    }

    private static bool TryDisjointWordGroups(AlternativePosition[] raw, AlternativePosition[] display, ulong roots,
        CancellationToken token, out AlternativeAlignedHit[] hits)
    {
        hits = [];
        var rawGroups = new int[raw.Length]; var displayGroups = new int[display.Length];
        var wordGroups = new Dictionary<int, int>();
        var groups = new List<HashSet<int>>();
        if (!ReadGroups(raw, rawGroups) || !ReadGroups(display, displayGroups)) return false;
        var available = new Dictionary<int, Queue<int>>();
        for (var i = 0; i < raw.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!available.TryGetValue(rawGroups[i], out var indexes)) available.Add(rawGroups[i], indexes = new());
            indexes.Enqueue(i);
        }
        var matches = Enumerable.Repeat(-1, raw.Length).ToArray();
        var unmatched = new List<AlternativePosition>();
        for (var i = 0; i < display.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (available.TryGetValue(displayGroups[i], out var indexes) && indexes.TryDequeue(out var index)) matches[index] = i;
            else unmatched.Add(display[i]);
        }
        hits = new AlternativeAlignedHit[checked(raw.Length + unmatched.Count)];
        var rawIndex = 0; var displayIndex = 0;
        for (var i = 0; i < hits.Length; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            var takeRaw = rawIndex < raw.Length && (displayIndex >= unmatched.Count ||
                raw[rawIndex].Offset < unmatched[displayIndex].Offset ||
                raw[rawIndex].Offset == unmatched[displayIndex].Offset && raw[rawIndex].Length <= unmatched[displayIndex].Length);
            if (takeRaw)
            {
                hits[i] = new(raw[rawIndex], matches[rawIndex] < 0 ? null : display[matches[rawIndex]]);
                rawIndex++;
            }
            else hits[i] = new(null, unmatched[displayIndex++]);
        }
        token.ThrowIfCancellationRequested();
        return true;

        bool ReadGroups(AlternativePosition[] positions, int[] result)
        {
            var words = new HashSet<int>();
            for (var i = 0; i < positions.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                words.Clear();
                foreach (var evidence in positions[i].Evidence)
                {
                    if ((evidence.Roots & roots) == 0) continue;
                    words.Add(evidence.Word);
                }
                if (words.Count == 0) throw new InvalidDataException("单元格匹配归属无法确认。");
                int? group = null;
                foreach (var word in words)
                    if (wordGroups.TryGetValue(word, out var existing))
                    {
                        if (group is not null && group != existing) return false;
                        group = existing;
                    }
                if (group is { } known)
                {
                    if (!groups[known].SetEquals(words)) return false;
                    result[i] = known;
                }
                else
                {
                    var created = groups.Count;
                    groups.Add(new(words));
                    foreach (var word in words) wordGroups.Add(word, created);
                    result[i] = created;
                }
            }
            return true;
        }
    }

    private static bool OneWord(AlternativePosition[] raw, AlternativePosition[] display, ulong roots, CancellationToken token)
    {
        int? word = null;
        foreach (var position in raw.Concat(display))
            foreach (var evidence in position.Evidence)
            {
                token.ThrowIfCancellationRequested();
                if ((evidence.Roots & roots) == 0) continue;
                if (word is null) word = evidence.Word;
                else if (word != evidence.Word) return false;
            }
        return word is not null;
    }

    private static bool SameOrderedPairing(AlternativePosition[] raw, AlternativePosition[] display, ulong roots, CancellationToken token)
    {
        // Every display's first eligible word reaches every raw position, so the general matcher pairs in order.
        var common = raw[0].Evidence.Where(e => (e.Roots & roots) != 0).Select(e => e.Word).ToHashSet();
        foreach (var position in raw.Skip(1))
        {
            token.ThrowIfCancellationRequested();
            common.IntersectWith(position.Evidence.Where(e => (e.Roots & roots) != 0).Select(e => e.Word));
            if (common.Count == 0) return false;
        }
        foreach (var position in display)
        {
            token.ThrowIfCancellationRequested();
            var first = position.Evidence.First(e => (e.Roots & roots) != 0);
            if (!common.Contains(first.Word)) return false;
        }
        return true;
    }

    private static AlternativePosition[] Positions(AlternativeEvidence[] source, ulong roots, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        var ordered = true;
        for (var i = 0; i < source.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var hit = source[i];
            if (hit.Offset < 0 || hit.Length < 1 || hit.Offset > long.MaxValue - hit.Length || hit.Word < 0 || hit.Roots == 0)
                throw new InvalidDataException("单元格匹配位置无效。");
            if (i > 0 && (source[i - 1].Offset > hit.Offset ||
                source[i - 1].Offset == hit.Offset && source[i - 1].Length > hit.Length)) ordered = false;
        }
        if (ordered)
        {
            var result = new List<AlternativePosition>();
            for (var first = 0; first < source.Length;)
            {
                token.ThrowIfCancellationRequested();
                var last = first + 1;
                var included = (source[first].Roots & roots) != 0;
                while (last < source.Length && source[last].Offset == source[first].Offset && source[last].Length == source[first].Length)
                {
                    if ((last & 255) == 0) token.ThrowIfCancellationRequested();
                    included |= (source[last].Roots & roots) != 0;
                    last++;
                }
                if (included) result.Add(new(source[first].Offset, source[first].Length, source.AsSpan(first, last - first).ToArray()));
                first = last;
            }
            return result.ToArray();
        }
        return source.GroupBy(hit => (hit.Offset, hit.Length)).OrderBy(group => group.Key.Offset).ThenBy(group => group.Key.Length)
            .Where(group => group.Any(hit => (hit.Roots & roots) != 0))
            .Select(group => new AlternativePosition(group.Key.Offset, group.Key.Length, group.ToArray())).ToArray();
    }
}
