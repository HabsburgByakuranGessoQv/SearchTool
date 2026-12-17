using System.IO;
using System.Numerics;
using Search.Contracts;
using Search.Engine;

namespace Search.Application;

internal sealed record AlternativeNavigationPage(HitNavigationLocation[] Locations, long EligibleCount, bool HasPrevious, bool HasNext, long? FirstOrdinal);
// A replay key is valid only for the same verified source, layout and rule snapshot.
internal sealed record AlternativeAnchorReplay(ContentAlternativeGroup Group, int Word, long Index);

// Logical positions are consumed in source order; only one cell and one requested page are retained.
internal sealed class AlternativeNavigationCollector : IDisposable
{
    private sealed class Candidate(HitNavigationLocation location, long ordinal)
    {
        internal HitNavigationLocation Location { get; set; } = location;
        internal long Ordinal { get; } = ordinal;
        internal (int Word, long Index)? LargeKey { get; set; }
    }
    private readonly AlternativeEvidenceCollector collector;
    private readonly string[] ids;
    private readonly ulong included;
    private readonly NavigationCursor? cursor;
    private readonly NavigationCursor? anchor;
    private readonly AlternativeAnchorReplay? replay;
    private readonly bool backward;
    private readonly int pageSize, maxCharacters;
    private readonly AlternativeWorkBudget budget;
    private readonly Func<long, string?> describe;
    private readonly Func<AlternativeEvidencePair, ulong, AlternativeAlignedHit[]>? onGroup;
    private readonly Action<ContentAlternativeGroup, long, long[]>? onLarge;
    private readonly Action<HitNavigationLocation>? onLocation;
    private readonly CancellationToken token;
    private readonly Queue<Candidate> retained = new();
    private readonly List<AlternativeEvidence> ordinary = [];
    private NavigationCursor? previous;
    private long eligible;
    private long largeStart;
    private ContentAlternativeGroup? largeGroup;
    private readonly Dictionary<int, long> largeRawCounts = new(), largeDisplayCounts = new();
    private Dictionary<(int Word, long Index), Candidate>? largeCandidates;
    private LargeReportPairSpool? largeReport;
    private bool finished;
    internal NavigationCursor? ResolvedAnchor { get; private set; }
    internal AlternativeAnchorReplay? AnchorReplay { get; private set; }

    internal AlternativeNavigationCollector(IReadOnlyList<ContentRange> ranges, IReadOnlyList<ContentAlternativeGroup> groups,
        string[] ids, int? selectedRoot, NavigationCursor? cursor, bool backward, int pageSize, int maxCharacters,
        int maxCellEvidence, long maxComparisons, Func<long, string?> describe, CancellationToken token,
        Func<AlternativeEvidencePair, ulong, AlternativeAlignedHit[]>? onGroup = null, AlternativeWorkBudget? sharedBudget = null,
        Action<ContentAlternativeGroup, long, long[]>? onLarge = null, NavigationCursor? anchor = null,
        AlternativeAnchorReplay? replay = null, Action<HitNavigationLocation>? onLocation = null)
    {
        ArgumentNullException.ThrowIfNull(groups); ArgumentNullException.ThrowIfNull(ids); ArgumentNullException.ThrowIfNull(describe);
        if (ids.Length is < 1 or > 64 || ids.Any(id => id is null) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length ||
            selectedRoot is { } root && (root < 0 || root >= ids.Length) || pageSize is < 1 or > 200 ||
            maxCharacters is < 1 or > 32768 || maxComparisons < 0 ||
            cursor is { } boundary && (boundary.Offset < 0 || boundary.Length < 1 || boundary.Offset > long.MaxValue - boundary.Length) ||
            anchor is { } target && (target.Offset < 0 || target.Length < 1 || target.Offset > long.MaxValue - target.Length) ||
            replay is not null && (anchor is not null || replay.Index < 0 || !groups.Contains(replay.Group)))
            throw new ArgumentException("位置查找信息无效。");
        this.ids = ids.ToArray(); included = selectedRoot is { } selected ? 1UL << selected : ulong.MaxValue;
        this.cursor = cursor; this.anchor = anchor; this.replay = replay; this.backward = backward; this.pageSize = pageSize; this.maxCharacters = maxCharacters;
        budget = sharedBudget ?? new AlternativeWorkBudget(maxComparisons);
        this.describe = describe; this.token = token; this.onGroup = onGroup; this.onLarge = onLarge; this.onLocation = onLocation;
        collector = new(ranges, groups, maxCellEvidence, OnGroup, token, OnOrdinary,
            onLarge is null ? null : BeginLarge, onLarge is null ? null : DisplayLarge, onLarge is null ? null : FinishLarge);
    }

    internal void Observe(long offset, int length, int word, ulong roots, string block, int start)
    {
        if (finished) throw new InvalidOperationException("位置读取已经结束。");
        token.ThrowIfCancellationRequested();
        if (ids.Length < 64 && (roots >> ids.Length) != 0) throw new InvalidDataException("规则归属无法确认。");
        collector.Observe(offset, length, word, roots, block, start);
    }

    internal AlternativeNavigationPage Complete()
    {
        if (finished) throw new InvalidOperationException("位置读取已经结束。");
        collector.Complete(); FlushOrdinary(); finished = true; token.ThrowIfCancellationRequested();
        var candidates = retained.ToArray(); var chosen = new List<Candidate>(candidates.Length); var characters = 0;
        if (backward)
        {
            for (var i = candidates.Length - 1; i >= 0; i--) if (!Take(candidates[i])) break;
            chosen.Reverse();
        }
        else foreach (var candidate in candidates) if (!Take(candidate)) break;
        return new(chosen.Select(candidate => candidate.Location).ToArray(), eligible,
            chosen.Count > 0 && chosen[0].Ordinal > 0, chosen.Count > 0 && chosen[^1].Ordinal + 1 < eligible,
            chosen.Count == 0 ? null : chosen[0].Ordinal + 1);

        bool Take(Candidate candidate)
        {
            var length = candidate.Location.Length + (candidate.Location.Alternative?.Length ?? 0);
            if (length > maxCharacters - characters)
            {
                if (chosen.Count == 0) throw new InvalidDataException("单个匹配位置过大，无法显示。");
                return false;
            }
            characters += length; chosen.Add(candidate); return true;
        }
    }

    private void OnOrdinary(AlternativeEvidence hit)
    {
        if (ordinary.Count != 0 && (ordinary[0].Offset != hit.Offset || ordinary[0].Length != hit.Length)) FlushOrdinary();
        ordinary.Add(hit);
    }

    private void FlushOrdinary()
    {
        if (ordinary.Count == 0) return;
        var first = ordinary[0]; var position = new AlternativePosition(first.Offset, first.Length, ordinary.ToArray());
        ordinary.Clear();
        var relevant = position.Evidence.FirstOrDefault(hit => (hit.Roots & included) != 0);
        if (relevant.Roots == 0) return;
        var candidate = Add(position, null);
        if (largeGroup is not null && largeCandidates is null)
        {
            var wordIndex = largeRawCounts.GetValueOrDefault(relevant.Word);
            largeRawCounts[relevant.Word] = checked(wordIndex + 1);
            largeReport?.AppendRaw(relevant.Word, Location(position));
            if (replay is { } target && target.Group == largeGroup && target.Word == relevant.Word && target.Index == wordIndex)
                ResolvedAnchor = new(position.Offset, position.Length);
            if (candidate is not null) candidate.LargeKey = (relevant.Word, wordIndex);
        }
    }

    private void OnGroup(AlternativeEvidencePair group)
    {
        FlushOrdinary();
        AlternativeAlignedHit[] aligned;
        if (onGroup is not null) aligned = onGroup(group, included);
        else if (!AlternativeEvidenceAlignment.TryAlign(group, included, budget, token, out aligned))
            throw new AlternativeCapacityException();
        foreach (var hit in aligned) Add(hit.Raw ?? hit.Display!, hit.Raw is null ? null : hit.Display);
    }

    private void BeginLarge(ContentAlternativeGroup group)
    {
        FlushOrdinary();
        if (largeGroup is not null) throw new InvalidDataException("单元格匹配顺序无效。");
        if (onLocation is not null) largeReport = new LargeReportPairSpool();
        largeGroup = group; largeStart = eligible; largeCandidates = null;
        largeRawCounts.Clear(); largeDisplayCounts.Clear();
    }

    private void DisplayLarge(AlternativeEvidence hit, ulong pairableRoots, bool pairableGlobal)
    {
        if (largeGroup is null) throw new InvalidDataException("单元格匹配顺序无效。");
        if (largeCandidates is null)
        {
            FlushOrdinary();
            largeCandidates = retained.Where(candidate => candidate.Ordinal >= largeStart)
                .Where(candidate => candidate.LargeKey is not null)
                .ToDictionary(candidate => candidate.LargeKey!.Value);
        }
        if ((hit.Roots & included) == 0) return;
        var position = new AlternativePosition(hit.Offset, hit.Length, [hit]);
        if (!(included == ulong.MaxValue ? pairableGlobal : (pairableRoots & included) != 0))
        { largeReport?.AppendUnpaired(Location(position)); Add(position, null); return; }
        var displayIndex = largeDisplayCounts.GetValueOrDefault(hit.Word);
        largeDisplayCounts[hit.Word] = checked(displayIndex + 1);
        if (displayIndex < largeRawCounts.GetValueOrDefault(hit.Word))
        {
            largeReport?.Pair(hit.Word, Location(position));
            if (largeCandidates.TryGetValue((hit.Word, displayIndex), out var candidate))
            {
                var second = Location(position);
                candidate.Location = candidate.Location with { Alternative = new(second.Offset, second.Length, second.Word,
                    second.Location, second.RuleIds, second.ContextOffset, second.ContextText) };
                if (anchor is { } target && target.Offset == hit.Offset && target.Length == hit.Length)
                    ResolvedAnchor = new(candidate.Location.Offset, candidate.Location.Length);
            }
            else if (anchor is { } target && target.Offset == hit.Offset && target.Length == hit.Length)
                AnchorReplay = new(largeGroup, hit.Word, displayIndex);
        }
        else { largeReport?.AppendUnpaired(Location(position)); Add(position, null); }
    }

    private void FinishLarge(long paired, long[] reductions)
    {
        FlushOrdinary();
        var group = largeGroup ?? throw new InvalidDataException("单元格匹配顺序无效。");
        onLarge!(group, paired, reductions);
        if (largeReport is not null)
        {
            largeReport.Emit(onLocation!, token);
            largeReport.Dispose(); largeReport = null;
        }
        largeGroup = null; largeCandidates = null; largeRawCounts.Clear(); largeDisplayCounts.Clear();
    }

    private Candidate? Add(AlternativePosition primary, AlternativePosition? alternative)
    {
        token.ThrowIfCancellationRequested();
        var current = new NavigationCursor(primary.Offset, primary.Length);
        if (anchor is { } target && (Compare(current, target) == 0 || alternative is not null &&
            alternative.Offset == target.Offset && alternative.Length == target.Length)) ResolvedAnchor = current;
        if (previous is { } prior && Compare(current, prior) <= 0) throw new InvalidDataException("匹配位置顺序无法确认。");
        previous = current; var ordinal = eligible; eligible = checked(eligible + 1);
        if (onLocation is not null && largeReport is null)
        {
            var primaryLocation = Location(primary);
            if (alternative is not null)
            {
                var secondary = Location(alternative);
                primaryLocation = primaryLocation with { Alternative = new(secondary.Offset, secondary.Length, secondary.Word,
                    secondary.Location, secondary.RuleIds, secondary.ContextOffset, secondary.ContextText) };
            }
            onLocation(primaryLocation);
        }
        if (cursor is { } boundary && (backward ? Compare(current, boundary) >= 0 : Compare(current, boundary) <= 0)) return null;
        if (!backward && retained.Count == pageSize) return null;
        if (backward && retained.Count == pageSize) retained.Dequeue();
        var first = Location(primary);
        if (alternative is not null)
        {
            var second = Location(alternative);
            first = first with { Alternative = new(second.Offset, second.Length, second.Word, second.Location,
                second.RuleIds, second.ContextOffset, second.ContextText) };
        }
        var candidate = new Candidate(first, ordinal);
        retained.Enqueue(candidate);
        return candidate;
    }

    private HitNavigationLocation Location(AlternativePosition position)
    {
        var excerpt = AlternativeEvidenceExcerpt.Create(position.Evidence[0]);
        var roots = position.Evidence.Aggregate(0UL, (mask, hit) => mask | hit.Roots);
        var mapped = new List<string>(BitOperations.PopCount(roots));
        while (roots != 0)
        {
            var index = BitOperations.TrailingZeroCount(roots);
            if (index >= ids.Length) throw new InvalidDataException("规则归属无法确认。");
            mapped.Add(ids[index]); roots &= roots - 1;
        }
        return new(position.Offset, position.Length, excerpt.Word, describe(position.Offset), mapped.ToArray(),
            excerpt.ContextOffset, excerpt.ContextText);
    }

    private static int Compare(NavigationCursor left, NavigationCursor right)
    {
        var order = left.Offset.CompareTo(right.Offset);
        return order != 0 ? order : left.Length.CompareTo(right.Length);
    }

    public void Dispose() { largeReport?.Dispose(); largeReport = null; }
}
