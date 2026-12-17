using Search.Engine;

namespace Search.Application;

// A physical occurrence is evidence, but is not a lower bound on logical cell
// matches when raw/display representations could not be reconciled.
internal static class AlternativeCountSafety
{
    internal const string UnconfirmedReason = "原值与显示值的合并次数未确定；已保存的位置仅供核对，不代表命中总数。";

    internal static MatchEvaluation WithholdPositiveCounts(MatchEvaluation physical) => physical with
    {
        Count = 0,
        CountComplete = physical.Count == 0 && physical.CountComplete && physical.Rules.All(rule => rule.Count == 0 && rule.CountComplete),
        Rules = physical.Rules.Select(rule => rule.Count == 0 ? rule : rule with
        {
            Count = 0,
            CountComplete = false
        }).ToArray()
    };
}
