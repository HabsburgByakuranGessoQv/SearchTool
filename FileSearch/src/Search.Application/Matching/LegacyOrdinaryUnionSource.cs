using System.Numerics;
using Search.Engine;

namespace Search.Application;

// The union remains provisional until all sources and the caller's shared source identity are confirmed.
internal static class LegacyOrdinaryUnionSource
{
    internal static async Task<MatchEvaluation> AddAsync(CompiledCondition matcher, TextReader reader,
        LegacyPositionUnion union, int sourceIndex, IReadOnlyList<int> bodyToRoot, ulong activeRoots,
        Func<bool> sourceComplete, Func<long, int, bool>? occurrenceAllowed, MetadataText? metadata,
        TextLineBreaks lineBreaks, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(matcher);
        return await AddAsync(reader, union, sourceIndex, bodyToRoot, activeRoots, sourceComplete,
            observe => matcher.EvaluateEvidenceStreamAsync(reader, observe, token, sourceComplete, occurrenceAllowed,
                metadata, activeRoots, lineBreaks), token).ConfigureAwait(false);
    }

    internal static async Task<MatchEvaluation> AddAsync(TextReader reader, LegacyPositionUnion union, int sourceIndex,
        IReadOnlyList<int> bodyToRoot, ulong activeRoots, Func<bool> sourceComplete,
        Func<Action<long, int, ulong, string, int>, Task<MatchEvaluation>> evaluate, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(union);
        try
        {
            ArgumentNullException.ThrowIfNull(reader); ArgumentNullException.ThrowIfNull(evaluate);
            ArgumentNullException.ThrowIfNull(bodyToRoot); ArgumentNullException.ThrowIfNull(sourceComplete);
            if (reader is ILegacySharedReplayReader shared)
            {
                if (!shared.IsAtStart) throw new InvalidDataException("匹配来源位置无法确认。");
                union.BindSource(sourceIndex, shared.SharedSource);
            }
            if (bodyToRoot.Count is < 1 or > 64) throw new ArgumentException("规则位置映射无效。", nameof(bodyToRoot));
            var mapping = bodyToRoot.ToArray();
            if (mapping.Any(root => root is < 0 or >= 64) || mapping.Distinct().Count() != mapping.Length ||
                mapping.Length < 64 && (activeRoots >> mapping.Length) != 0)
                throw new ArgumentException("规则位置映射无效。", nameof(bodyToRoot));
            token.ThrowIfCancellationRequested();
            var result = await evaluate((offset, length, roots, _, _) =>
            {
                if (roots == 0 || (roots & ~activeRoots) != 0) throw new InvalidDataException("规则位置来源无效。");
                ulong mapped = 0;
                while (roots != 0)
                {
                    var index = BitOperations.TrailingZeroCount(roots);
                    if (index >= mapping.Length) throw new InvalidDataException("规则位置映射不完整。");
                    mapped |= 1UL << mapping[index];
                    roots &= roots - 1;
                }
                union.Add(sourceIndex, offset, length, mapped, token);
            }).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (reader is ILegacySharedReplayReader { ReachedEnd: false })
                throw new InvalidDataException("匹配正文未完整读取。");
            if (result.Rules.Count != mapping.Length) throw new InvalidDataException("规则结果不完整。");
            var confirmed = result.CountComplete && sourceComplete();
            token.ThrowIfCancellationRequested();
            union.Confirm(sourceIndex, confirmed, confirmed ? result.Count : null);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch { union.Invalidate(); throw; }
    }
}
