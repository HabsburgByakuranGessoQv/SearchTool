namespace Search.Contracts;

/// <summary>Combines recorded rule outcomes without treating unknown as a match or a rejection.</summary>
public static class RuleResultLogic
{
    public static MatchStatus Combine(ReadOnlySpan<MatchStatus> outcomes, RuleRelation relation, bool requireFirst = false)
    {
        if (outcomes.IsEmpty || !Enum.IsDefined(relation) || requireFirst && (relation != RuleRelation.Any || outcomes.Length < 2))
            throw new ArgumentException("规则组合无效。");
        var anyMatched = false;
        var anyUnmatched = false;
        var anyUnknown = false;
        for (var index = requireFirst ? 1 : 0; index < outcomes.Length; index++)
        {
            switch (outcomes[index])
            {
                case MatchStatus.Matched: anyMatched = true; break;
                case MatchStatus.NotMatched: anyUnmatched = true; break;
                case MatchStatus.Undetermined: anyUnknown = true; break;
                default: throw new ArgumentException("规则结果无效。");
            }
        }
        var combined = relation == RuleRelation.All
            ? anyUnmatched ? MatchStatus.NotMatched : anyUnknown ? MatchStatus.Undetermined : MatchStatus.Matched
            : anyMatched ? MatchStatus.Matched : anyUnknown ? MatchStatus.Undetermined : MatchStatus.NotMatched;
        if (!requireFirst) return combined;
        return outcomes[0] switch
        {
            MatchStatus.NotMatched => MatchStatus.NotMatched,
            MatchStatus.Matched => combined,
            MatchStatus.Undetermined => combined == MatchStatus.NotMatched ? MatchStatus.NotMatched : MatchStatus.Undetermined,
            _ => throw new ArgumentException("规则结果无效。")
        };
    }
}
