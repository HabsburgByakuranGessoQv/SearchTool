using System.Numerics;
using Search.Engine;

namespace Search.Application;

internal static class LegacyOrdinaryTermSource
{
    internal static Task<MatchEvaluation> AddAsync(CompiledCondition matcher, TextReader reader, LegacyTermSpool spool,
        LegacyReportTermSlots slots, int sourceIndex, IReadOnlyList<int> bodyToRoot, ulong activeRoots,
        Func<bool> sourceComplete, Func<long, int, bool>? occurrenceAllowed, MetadataText? metadata,
        TextLineBreaks lineBreaks, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(matcher);
        return AddAsync(reader, spool, slots, sourceIndex, bodyToRoot, activeRoots, sourceComplete,
            (position, term) => matcher.EvaluateTermEvidenceAsync(reader, position, term, token, sourceComplete,
                occurrenceAllowed, metadata, activeRoots, lineBreaks), token);
    }

    internal static async Task<MatchEvaluation> AddAsync(TextReader reader, LegacyTermSpool spool,
        LegacyReportTermSlots slots, int sourceIndex, IReadOnlyList<int> bodyToRoot, ulong activeRoots,
        Func<bool> sourceComplete,
        Func<Action<long, int, ulong, string, int>, Action<long, int, ConfiguredMatchTerm, ulong, string, int>, Task<MatchEvaluation>> evaluate,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(spool);
        try
        {
            ArgumentNullException.ThrowIfNull(reader); ArgumentNullException.ThrowIfNull(slots);
            ArgumentNullException.ThrowIfNull(bodyToRoot); ArgumentNullException.ThrowIfNull(sourceComplete); ArgumentNullException.ThrowIfNull(evaluate);
            if (reader is not ILegacySharedReplayReader shared || !shared.IsAtStart)
                throw new InvalidDataException("关键词来源位置无法确认。");
            if (bodyToRoot.Count is < 1 or > 64) throw new ArgumentException("规则位置映射无效。", nameof(bodyToRoot));
            var mapping = bodyToRoot.ToArray();
            if (mapping.Any(root => root is < 0 or >= 64) || mapping.Distinct().Count() != mapping.Length ||
                mapping.Length < 64 && (activeRoots >> mapping.Length) != 0)
                throw new ArgumentException("规则位置映射无效。", nameof(bodyToRoot));
            spool.BindSource(sourceIndex, shared.SharedSource);
            long positions = 0;
            var result = await evaluate((offset, length, roots, block, start) =>
            {
                Validate(offset, length, roots, block, start);
                positions = checked(positions + 1);
            }, (offset, length, term, roots, block, start) =>
            {
                Validate(offset, length, roots, block, start);
                var mappedTerm = slots.Map(sourceIndex, 0, term);
                spool.Add(sourceIndex, offset, length, mappedTerm.Slot, MapRoots(roots), token);
            }).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!shared.ReachedEnd || result.Rules.Count != mapping.Length || result.Count != positions)
                throw new InvalidDataException("关键词正文或位置数量无法确认。");
            var confirmed = result.CountComplete && sourceComplete();
            token.ThrowIfCancellationRequested();
            spool.Confirm(sourceIndex, confirmed);
            token.ThrowIfCancellationRequested();
            return result;

            void Validate(long offset, int length, ulong roots, string block, int start)
            {
                token.ThrowIfCancellationRequested();
                if (offset < 0 || length is < 1 or > 32768 || offset > long.MaxValue - length || roots == 0 ||
                    (roots & ~activeRoots) != 0 || block is null || start < 0 || start > block.Length - length)
                    throw new InvalidDataException("关键词位置无法确认。");
            }

            ulong MapRoots(ulong roots)
            {
                ulong mapped = 0;
                while (roots != 0)
                {
                    var index = BitOperations.TrailingZeroCount(roots);
                    if (index >= mapping.Length) throw new InvalidDataException("规则位置映射不完整。");
                    mapped |= 1UL << mapping[index]; roots &= roots - 1;
                }
                return mapped;
            }
        }
        catch { spool.Invalidate(); throw; }
    }
}
