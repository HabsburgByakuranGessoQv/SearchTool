using System.IO;
using System.Numerics;
using Search.Engine;

namespace Search.Application;

internal sealed record AlternativeCounts(long Total, long[] Rules);

// Count reductions are provisional until the complete read and all grouped cells succeed.
internal sealed class AlternativeCountReducer
{
    private readonly AlternativeWorkBudget budget;
    private readonly long[] reductions = new long[64];
    private long reduction;
    private int previousGroup = -1;
    private bool failed, finished;

    internal AlternativeCountReducer(long maxComparisons) : this(new AlternativeWorkBudget(maxComparisons))
    { if (maxComparisons < 0) throw new ArgumentOutOfRangeException(nameof(maxComparisons)); }
    internal AlternativeCountReducer(AlternativeWorkBudget budget) => this.budget = budget ?? throw new ArgumentNullException(nameof(budget));

    internal bool TryAdd(AlternativeEvidencePair pair, CancellationToken token) =>
        TryAdd(pair, ulong.MaxValue, token, out _);

    internal void AddLarge(ContentAlternativeGroup group, long paired, long[] perRule, CancellationToken token)
    {
        if (failed || finished) throw new InvalidOperationException("匹配统计已经结束。");
        try
        {
            token.ThrowIfCancellationRequested();
            if (group.RawRangeIndex <= previousGroup || group.DisplayRangeIndex != group.RawRangeIndex + 1 ||
                paired < 0 || perRule is not { Length: 64 } || perRule.Any(count => count < 0 || count > paired))
                throw new InvalidDataException("单元格匹配统计无法确认。");
            reduction = checked(reduction + paired);
            for (var index = 0; index < perRule.Length; index++)
                reductions[index] = checked(reductions[index] + perRule[index]);
            previousGroup = group.DisplayRangeIndex;
        }
        catch { failed = true; throw; }
    }

    internal bool TryAdd(AlternativeEvidencePair pair, ulong selectedRoots, CancellationToken token,
        out AlternativeAlignedHit[] selectedAlignment)
    {
        ArgumentNullException.ThrowIfNull(pair);
        if (selectedRoots != ulong.MaxValue && !BitOperations.IsPow2(selectedRoots))
            throw new ArgumentOutOfRangeException(nameof(selectedRoots));
        selectedAlignment = [];
        if (failed || finished) throw new InvalidOperationException("匹配统计已经结束。");
        try
        {
            if (pair.Group.RawRangeIndex <= previousGroup ||
                pair.Group.DisplayRangeIndex != pair.Group.RawRangeIndex + 1)
                throw new InvalidDataException("单元格匹配顺序无效。");
            if (!AlternativeEvidenceAlignment.TryAlign(pair, ulong.MaxValue, budget, token, out var all))
            { failed = true; return false; }
            if (selectedRoots == ulong.MaxValue) selectedAlignment = all;
            if (pair.Raw.Length == 0 || pair.Display.Length == 0)
            {
                if (selectedRoots != ulong.MaxValue &&
                    !AlternativeEvidenceAlignment.TryAlign(pair, selectedRoots, budget, token, out selectedAlignment))
                { failed = true; return false; }
                previousGroup = pair.Group.DisplayRangeIndex;
                return true;
            }
            var local = new long[64];
            ulong commonRoots = ulong.MaxValue;
            ulong CollectRoots(AlternativeEvidence[] evidence)
            {
                ulong all = 0;
                for (var index = 0; index < evidence.Length; index++)
                {
                    if ((index & 255) == 0) token.ThrowIfCancellationRequested();
                    all |= evidence[index].Roots;
                    commonRoots &= evidence[index].Roots;
                }
                return all;
            }
            var rawRoots = CollectRoots(pair.Raw);
            var displayRoots = CollectRoots(pair.Display);
            var roots = rawRoots | displayRoots;
            var sharedRoots = commonRoots == roots;
            var rawCounts = CountPositions(pair.Raw, !sharedRoots, token);
            var displayCounts = CountPositions(pair.Display, !sharedRoots, token);
            var globalReduction = checked(rawCounts.Total + displayCounts.Total - all.LongLength);
            var ownershipGroups = sharedRoots ? new[] { roots } : PartitionRoots(pair.Raw, pair.Display, roots, token);
            foreach (var group in ownershipGroups)
            {
                token.ThrowIfCancellationRequested();
                var needsSelection = selectedRoots != ulong.MaxValue && (group & selectedRoots) != 0;
                if (!sharedRoots && !needsSelection && (rawRoots & displayRoots & group) == 0) continue;
                var mask = 1UL << BitOperations.TrailingZeroCount(group);
                AlternativeAlignedHit[] selected;
                if (sharedRoots) selected = all;
                else if (!AlternativeEvidenceAlignment.TryAlign(pair, mask, budget, token, out selected))
                { failed = true; selectedAlignment = []; return false; }
                if (needsSelection) selectedAlignment = selected;
                var remaining = group;
                while (remaining != 0)
                {
                    var index = BitOperations.TrailingZeroCount(remaining);
                    local[index] = sharedRoots ? globalReduction :
                        checked(rawCounts.Rules[index] + displayCounts.Rules[index] - selected.LongLength);
                    remaining &= remaining - 1;
                }
            }
            reduction = checked(reduction + globalReduction);
            for (var i = 0; i < local.Length; i++) reductions[i] = checked(reductions[i] + local[i]);
            previousGroup = pair.Group.DisplayRangeIndex;
            return true;
        }
        catch { failed = true; throw; }
    }

    // Rules in the same group have identical membership on every evidence item.
    internal static ulong[] PartitionRoots(AlternativeEvidence[] raw, AlternativeEvidence[] display, ulong roots, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (roots == 0) return [];
        var groups = new List<ulong> { roots };
        foreach (var hit in raw.Concat(display))
        {
            token.ThrowIfCancellationRequested();
            for (var index = groups.Count - 1; index >= 0; index--)
            {
                var present = groups[index] & hit.Roots;
                var absent = groups[index] & ~hit.Roots;
                if (present == 0 || absent == 0) continue;
                groups[index] = present;
                groups.Add(absent);
            }
            if (groups.Count == BitOperations.PopCount(roots)) break;
        }
        return groups.ToArray();
    }

    internal AlternativeCounts Complete(MatchEvaluation baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        if (failed || finished) throw new InvalidOperationException("匹配统计已经结束或不完整。");
        finished = true;
        if (baseline.Rules.Count > reductions.Length || baseline.Count < reduction ||
            reductions.Skip(baseline.Rules.Count).Any(value => value != 0))
            throw new InvalidDataException("单元格匹配统计无法确认。");
        var rules = new long[baseline.Rules.Count];
        for (var i = 0; i < rules.Length; i++)
        {
            if (baseline.Rules[i].Count < reductions[i]) throw new InvalidDataException("规则匹配统计无法确认。");
            rules[i] = baseline.Rules[i].Count - reductions[i];
        }
        return new(baseline.Count - reduction, rules);
    }

    internal static (long Total, long[] Rules) CountPositions(AlternativeEvidence[] source, bool includeRules, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        var rules = includeRules ? new long[64] : [];
        long total = 0;
        void Add(ulong roots)
        {
            total++;
            if (!includeRules) return;
            while (roots != 0)
            {
                var index = BitOperations.TrailingZeroCount(roots);
                rules[index]++;
                roots &= roots - 1;
            }
        }
        (long Offset, int Length)? previous = null;
        ulong positionRoots = 0;
        for (var index = 0; index < source.Length; index++)
        {
            if ((index & 255) == 0) token.ThrowIfCancellationRequested();
            var hit = source[index];
            if (index > 0 && (source[index - 1].Offset > hit.Offset ||
                source[index - 1].Offset == hit.Offset && source[index - 1].Length > hit.Length))
            {
                total = 0;
                Array.Clear(rules);
                var distinct = new Dictionary<(long, int), ulong>();
                for (var i = 0; i < source.Length; i++)
                {
                    if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                    var key = (source[i].Offset, source[i].Length);
                    distinct[key] = distinct.GetValueOrDefault(key) | source[i].Roots;
                }
                foreach (var roots in distinct.Values) { token.ThrowIfCancellationRequested(); Add(roots); }
                return (total, rules);
            }
            var current = (hit.Offset, hit.Length);
            if (previous != current)
            {
                if (previous is not null) Add(positionRoots);
                previous = current;
                positionRoots = hit.Roots;
            }
            else positionRoots |= hit.Roots;
        }
        if (previous is not null) Add(positionRoots);
        token.ThrowIfCancellationRequested();
        return (total, rules);
    }
}
