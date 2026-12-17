using System.IO;

namespace Search.Application;

internal readonly record struct AlternativeEvidence(long Offset, int Length, int Word, ulong Roots, string? Block = null, int Start = 0);
internal sealed record AlternativeEvidencePair(ContentAlternativeGroup Group, AlternativeEvidence[] Raw, AlternativeEvidence[] Display);
internal sealed record AlternativeExcerpt(string Word, long ContextOffset, string ContextText);
internal sealed class AlternativeCapacityException : IOException;

internal static class AlternativeEvidenceExcerpt
{
    internal static AlternativeExcerpt Create(AlternativeEvidence hit)
    {
        if (hit.Block is not { } block || hit.Offset < hit.Start || hit.Start < 0 || hit.Length < 1 ||
            hit.Start > block.Length - hit.Length) throw new InvalidDataException("匹配内容无法确认。");
        var start = Math.Max(0, hit.Start - 400);
        var end = Math.Min(block.Length, hit.Start + hit.Length + 400);
        if (start > 0 && char.IsLowSurrogate(block[start]) && char.IsHighSurrogate(block[start - 1])) start--;
        if (end < block.Length && end > 0 && char.IsHighSurrogate(block[end - 1]) && char.IsLowSurrogate(block[end])) end++;
        if (start == 0 && char.IsLowSurrogate(block[start]) && start < hit.Start) start++;
        if (end == block.Length && char.IsHighSurrogate(block[end - 1]) && end > hit.Start + hit.Length) end--;
        return new(block.Substring(hit.Start, hit.Length), hit.Offset - hit.Start + start, block.Substring(start, end - start));
    }
}

// The recipient must discard earlier pairs if collecting the full read fails.
internal sealed class AlternativeEvidenceCollector
{
    private sealed class WordCounts
    {
        internal long Raw, Display;
        internal readonly long[] RawRules = new long[64], DisplayRules = new long[64];
    }
    private sealed class PositionGroup(int id, Dictionary<int, ulong> members)
    {
        internal int Id { get; } = id;
        internal Dictionary<int, ulong> Members { get; } = members;
        internal readonly Dictionary<int, ulong> RawCommon = new(), RawAny = new(), DisplayFirst = new();
        internal HashSet<int>? RawWords;
        internal readonly HashSet<int> DisplayFirstWords = new();
        internal ulong RawSeen;
    }
    private readonly (ContentAlternativeGroup Group, ContentRange Raw, ContentRange Display)[] groups;
    private readonly Action<AlternativeEvidencePair> emit;
    private readonly Action<AlternativeEvidence>? unpaired;
    private readonly Action<ContentAlternativeGroup>? beginLarge;
    private readonly Action<AlternativeEvidence, ulong, bool>? displayLarge;
    private readonly Action<long, long[]>? finishLarge;
    private readonly int limit;
    private readonly CancellationToken token;
    private readonly List<AlternativeEvidence> raw = [], display = [];
    private int index;
    private long previous = -1;
    private bool finished;
    private int streamedSide;
    private AlternativeEvidence? lastStreamed;
    private AlternativeEvidence? lastDisplay;
    private readonly List<AlternativeEvidence> pendingStream = [], pendingDisplay = [];
    private readonly Dictionary<int, int> pendingStreamWords = new(), pendingDisplayWords = new();
    private readonly Dictionary<int, PositionGroup> groupsByWord = new();
    private int nextSharedGroup = -1;
    private readonly Dictionary<int, WordCounts> wordCounts = new();
    private bool uniformStream;
    private ulong displayPairableRoots;
    private bool displayPairableGlobal;

    internal AlternativeEvidenceCollector(IReadOnlyList<ContentRange> ranges, IReadOnlyList<ContentAlternativeGroup> alternatives,
        int limit, Action<AlternativeEvidencePair> emit, CancellationToken token, Action<AlternativeEvidence>? unpaired = null,
        Action<ContentAlternativeGroup>? beginLarge = null, Action<AlternativeEvidence, ulong, bool>? displayLarge = null,
        Action<long, long[]>? finishLarge = null)
    {
        ArgumentNullException.ThrowIfNull(ranges); ArgumentNullException.ThrowIfNull(alternatives);
        ArgumentNullException.ThrowIfNull(emit);
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        this.limit = limit; this.emit = emit; this.unpaired = unpaired; this.token = token;
        this.beginLarge = beginLarge; this.displayLarge = displayLarge; this.finishLarge = finishLarge;
        if ((beginLarge is null) != (displayLarge is null) || (beginLarge is null) != (finishLarge is null))
            throw new ArgumentException("单元格流式处理信息不完整。");
        var frozen = ContentAlternativeGroup.Freeze(alternatives, ranges, token);
        groups = new (ContentAlternativeGroup, ContentRange, ContentRange)[frozen.Length];
        long end = 0;
        for (var i = 0; i < frozen.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var group = frozen[i]; var first = ranges[group.RawRangeIndex]; var second = ranges[group.DisplayRangeIndex];
            if (first.Offset < end || first.Offset < 0 || first.Offset > long.MaxValue - first.Length ||
                second.Offset < first.Offset + first.Length || second.Offset > long.MaxValue - second.Length)
                throw new InvalidDataException("文档内容关联位置无效。");
            end = second.Offset + second.Length;
            groups[i] = (group, first, second);
        }
    }

    internal void Observe(long offset, int length, int word, ulong roots, string block, int start)
    {
        if (finished) throw new InvalidOperationException("文档内容归集已经结束。");
        token.ThrowIfCancellationRequested();
        if (offset < previous || offset < 0 || length < 1 || offset > long.MaxValue - length || word < 0 || roots == 0 ||
            block is null || start < 0 || start > block.Length - length || offset < start)
            Fail("文档匹配位置无效。");
        previous = offset;
        while (index < groups.Length && offset >= groups[index].Display.Offset + groups[index].Display.Length) Flush();
        token.ThrowIfCancellationRequested();
        if (index == groups.Length || offset < groups[index].Raw.Offset)
        {
            try { unpaired?.Invoke(new(offset, length, word, roots, block, start)); }
            catch { finished = true; throw; }
            return;
        }
        var group = groups[index];
        var isRaw = offset < group.Raw.Offset + group.Raw.Length;
        var range = isRaw ? group.Raw : group.Display;
        if (offset < range.Offset || offset - range.Offset > range.Length - (long)length)
            Fail("文档匹配位置超出内容范围。");
        var current = new AlternativeEvidence(offset, length, word, roots, block, start);
        if (streamedSide != 0)
        {
            if (streamedSide == 1 && !isRaw)
            {
                StreamDisplay(current);
                return;
            }
            if (streamedSide != (isRaw ? 1 : 2)) { finished = true; throw new AlternativeCapacityException(); }
            Stream(current);
            return;
        }
        var target = isRaw ? raw : display;
        if (target.Count > 0 && target[^1] is var previousHit && previousHit.Offset == offset &&
            previousHit.Length == length && previousHit.Word == word)
        {
            if (previousHit.Block is null || !previousHit.Block.AsSpan(previousHit.Start, length).SequenceEqual(block.AsSpan(start, length)))
                Fail("文档匹配内容不一致。");
            target[^1] = previousHit with { Roots = previousHit.Roots | roots };
            return;
        }
        if (raw.Count + display.Count >= limit)
        {
            if (!isRaw && raw.Count != 0 && unpaired is not null && beginLarge is not null)
            {
                streamedSide = 1; uniformStream = true;
                try { beginLarge(group.Group); } catch { finished = true; throw; }
                foreach (var hit in raw) Stream(hit);
                raw.Clear();
                foreach (var hit in display) StreamDisplay(hit);
                display.Clear();
                StreamDisplay(current);
                return;
            }
            if (unpaired is null || (isRaw && display.Count != 0) || (!isRaw && raw.Count != 0))
            { finished = true; throw new AlternativeCapacityException(); }
            streamedSide = isRaw ? 1 : 2;
            if (isRaw && beginLarge is not null)
            {
                uniformStream = true;
                try { beginLarge(group.Group); } catch { finished = true; throw; }
            }
            foreach (var hit in target) Stream(hit);
            target.Clear();
            Stream(current);
            return;
        }
        target.Add(current);
    }

    internal void Complete()
    {
        if (finished) throw new InvalidOperationException("文档内容归集已经结束。");
        token.ThrowIfCancellationRequested();
        while (index < groups.Length) Flush();
        token.ThrowIfCancellationRequested();
        finished = true;
    }

    private void Flush()
    {
        token.ThrowIfCancellationRequested();
        FlushStream(); FlushDisplay();
        if (raw.Count != 0 || display.Count != 0)
        {
            try { emit(new(groups[index].Group, raw.ToArray(), display.ToArray())); }
            catch { finished = true; throw; }
        }
        if (streamedSide == 1 && beginLarge is not null)
        {
            var reductions = new long[64];
            long paired = 0;
            foreach (var counts in wordCounts.Values)
            {
                token.ThrowIfCancellationRequested();
                paired = checked(paired + Math.Min(counts.Raw, counts.Display));
                for (var i = 0; i < reductions.Length; i++)
                    reductions[i] = checked(reductions[i] + Math.Min(counts.RawRules[i], counts.DisplayRules[i]));
            }
            foreach (var group in groupsByWord.Values.Distinct())
            {
                token.ThrowIfCancellationRequested();
                if (group.Members.Count < 2 || !wordCounts.TryGetValue(group.Id, out var counts)) continue;
                if (counts.Raw > 0 && counts.Display > 0 &&
                    (group.RawWords is null || !group.DisplayFirstWords.IsSubsetOf(group.RawWords)))
                { finished = true; throw new AlternativeCapacityException(); }
                ulong both = 0;
                for (var i = 0; i < 64; i++) if (counts.RawRules[i] > 0 && counts.DisplayRules[i] > 0) both |= 1UL << i;
                foreach (var word in group.Members.Keys)
                    if ((group.DisplayFirst.GetValueOrDefault(word) & both & ~group.RawCommon.GetValueOrDefault(word)) != 0)
                    { finished = true; throw new AlternativeCapacityException(); }
            }
            try { finishLarge!(paired, reductions); }
            catch { finished = true; throw; }
        }
        raw.Clear(); display.Clear(); streamedSide = 0; lastStreamed = null; lastDisplay = null;
        pendingStream.Clear(); pendingDisplay.Clear(); pendingStreamWords.Clear(); pendingDisplayWords.Clear();
        groupsByWord.Clear(); nextSharedGroup = -1;
        wordCounts.Clear(); uniformStream = false; displayPairableRoots = 0; displayPairableGlobal = false; index++;
    }

    private void Stream(AlternativeEvidence hit)
    {
        token.ThrowIfCancellationRequested();
        if (pendingStream.Count != 0 && !SamePosition(pendingStream[0], hit)) FlushStream();
        AddPositionEvidence(pendingStream, pendingStreamWords, hit);
    }

    private void FlushStream()
    {
        token.ThrowIfCancellationRequested();
        if (pendingStream.Count == 0) return;
        var hit = CollapsePosition(pendingStream, pendingStreamWords, isDisplay: false);
        pendingStream.Clear(); pendingStreamWords.Clear();
        if (streamedSide == 1 && beginLarge is not null)
        {
            if (lastStreamed is { } prior && prior.Offset == hit.Offset && prior.Length == hit.Length) uniformStream = false;
            var counts = Counts(hit.Word);
            counts.Raw = checked(counts.Raw + 1);
            CountRoots(counts.RawRules, hit.Roots);
        }
        try { unpaired!(hit); }
        catch { finished = true; throw; }
        lastStreamed = hit;
    }

    private void StreamDisplay(AlternativeEvidence hit)
    {
        token.ThrowIfCancellationRequested();
        FlushStream();
        if (pendingDisplay.Count != 0 && !SamePosition(pendingDisplay[0], hit)) FlushDisplay();
        AddPositionEvidence(pendingDisplay, pendingDisplayWords, hit);
    }

    private void FlushDisplay()
    {
        token.ThrowIfCancellationRequested();
        if (pendingDisplay.Count == 0) return;
        var hit = CollapsePosition(pendingDisplay, pendingDisplayWords, isDisplay: true);
        pendingDisplay.Clear(); pendingDisplayWords.Clear();
        if (!uniformStream || displayLarge is null ||
            (lastDisplay is { } prior && prior.Offset == hit.Offset && prior.Length == hit.Length))
        { finished = true; throw new AlternativeCapacityException(); }
        var counts = Counts(hit.Word);
        if (displayPairableGlobal) counts.Display = checked(counts.Display + 1);
        CountRoots(counts.DisplayRules, displayPairableRoots);
        try { displayLarge(hit, displayPairableRoots, displayPairableGlobal); }
        catch { finished = true; throw; }
        lastDisplay = hit;
    }

    private WordCounts Counts(int word)
    {
        if (!wordCounts.TryGetValue(word, out var counts)) wordCounts.Add(word, counts = new());
        return counts;
    }

    private static bool SamePosition(AlternativeEvidence first, AlternativeEvidence second) =>
        first.Offset == second.Offset && first.Length == second.Length;

    private void AddPositionEvidence(List<AlternativeEvidence> pending, Dictionary<int, int> words, AlternativeEvidence hit)
    {
        if (words.TryGetValue(hit.Word, out var existing)) { pending[existing] = Merge(pending[existing], hit); return; }
        if (pending.Count != 0) _ = Merge(pending[0], hit);
        words.Add(hit.Word, pending.Count); pending.Add(hit);
    }

    private AlternativeEvidence CollapsePosition(List<AlternativeEvidence> pending, Dictionary<int, int> words, bool isDisplay)
    {
        PositionGroup? group = null;
        foreach (var hit in pending)
        {
            token.ThrowIfCancellationRequested();
            if (!groupsByWord.TryGetValue(hit.Word, out var existing)) continue;
            if (group is not null && !ReferenceEquals(group, existing))
            {
                var merged = isDisplay ? MergeDisplayOnlyGroup(group, existing) : null;
                if (merged is null) { uniformStream = false; group = existing; }
                else group = merged;
            }
            else group = existing;
        }
        if (group is null)
        {
            var id = pending.Count == 1 ? pending[0].Word : nextSharedGroup--;
            group = new(id, pending.ToDictionary(hit => hit.Word, hit => hit.Roots));
            foreach (var hit in pending) groupsByWord.Add(hit.Word, group);
        }
        else foreach (var hit in pending)
        {
            token.ThrowIfCancellationRequested();
            if (groupsByWord.ContainsKey(hit.Word)) continue;
            groupsByWord.Add(hit.Word, group); group.Members.Add(hit.Word, hit.Roots);
        }
        ulong union = 0;
        foreach (var hit in pending) { token.ThrowIfCancellationRequested(); union |= hit.Roots; }
        if (uniformStream)
        {
            if (isDisplay)
            {
                var globalFound = false;
                var remaining = union & group.RawSeen;
                var eligible = remaining;
                foreach (var hit in pending)
                {
                    token.ThrowIfCancellationRequested();
                    var available = group.RawAny.GetValueOrDefault(hit.Word);
                    if (!globalFound && available != 0)
                    { group.DisplayFirstWords.Add(hit.Word); globalFound = true; }
                    var first = remaining & hit.Roots & available;
                    if (first != 0) group.DisplayFirst[hit.Word] = group.DisplayFirst.GetValueOrDefault(hit.Word) | first;
                    remaining &= ~first;
                }
                displayPairableRoots = eligible & ~remaining;
                displayPairableGlobal = globalFound;
            }
            else
            {
                if (group.RawWords is null) group.RawWords = words.Keys.ToHashSet();
                else group.RawWords.IntersectWith(words.Keys);
                var first = union & ~group.RawSeen;
                foreach (var word in group.Members.Keys)
                {
                    token.ThrowIfCancellationRequested();
                    var roots = words.TryGetValue(word, out var index) ? pending[index].Roots : 0;
                    group.RawCommon[word] = (group.RawCommon.GetValueOrDefault(word) & (~union | roots)) | (first & roots);
                }
                foreach (var hit in pending)
                {
                    token.ThrowIfCancellationRequested();
                    group.RawAny[hit.Word] = group.RawAny.GetValueOrDefault(hit.Word) | hit.Roots;
                }
                group.RawSeen |= union;
            }
        }
        return pending[0] with { Word = group.Id, Roots = union };
    }

    private PositionGroup? MergeDisplayOnlyGroup(PositionGroup first, PositionGroup second)
    {
        if (first.RawWords is not null && second.RawWords is not null) return null;
        var target = first.RawWords is not null ? first : second;
        var source = ReferenceEquals(target, first) ? second : first;
        if (source.RawWords is not null || source.RawSeen != 0 || source.DisplayFirst.Count != 0 || source.DisplayFirstWords.Count != 0)
            return null;
        if (wordCounts.TryGetValue(source.Id, out var counts) &&
            (counts.Raw != 0 || counts.Display != 0 || counts.RawRules.Any(value => value != 0) || counts.DisplayRules.Any(value => value != 0)))
            return null;
        foreach (var (word, roots) in source.Members)
        {
            token.ThrowIfCancellationRequested();
            groupsByWord[word] = target;
            target.Members.Add(word, roots);
        }
        wordCounts.Remove(source.Id);
        return target;
    }

    private AlternativeEvidence Merge(AlternativeEvidence first, AlternativeEvidence second)
    {
        if (first.Block is null || second.Block is null ||
            !first.Block.AsSpan(first.Start, first.Length).SequenceEqual(second.Block.AsSpan(second.Start, second.Length)))
            Fail("文档匹配内容不一致。");
        return first with { Roots = first.Roots | second.Roots };
    }

    private static void CountRoots(long[] counts, ulong roots)
    {
        while (roots != 0)
        {
            var index = System.Numerics.BitOperations.TrailingZeroCount(roots);
            counts[index] = checked(counts[index] + 1);
            roots &= roots - 1;
        }
    }

    private void Fail(string message) { finished = true; throw new InvalidDataException(message); }
}
