namespace Search.Contracts;

// Earlier readers counted every fuzzy leaf, including duplicate legacy rows.
public static class LegacyFuzzyBudget
{
    public static bool Exceeded(ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SelectedRules is null) throw new ArgumentException("所选规则无效。");
        return Exceeded(Roots());

        IEnumerable<RuleCondition> Roots()
        {
            if (request.Content is not null) yield return request.Content;
            foreach (var rule in request.SelectedRules)
                yield return rule?.Condition ?? throw new ArgumentException("规则条件无效。");
        }
    }

    public static bool Exceeded(RuleCondition condition) => Exceeded([condition]);

    // Protocol 147 counts identical direct legacy rows only once; other fuzzy
    // conditions still share one budget across all roots in a request.
    public static bool Exceeded147(RuleCondition condition) => Exceeded147([condition]);

    // Expanded readers retain the ordinary fuzzy budget and separately bound
    // legacy LIKE patterns. Direct duplicate counted rows share their pattern.
    public static bool ExceededExpanded(RuleCondition condition) => ExceededExpanded([condition]);

    public static bool ExceededExpanded(ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SelectedRules is null) throw new ArgumentException("所选规则无效。");
        return ExceededExpanded(Roots());

        IEnumerable<RuleCondition> Roots()
        {
            if (request.Content is not null) yield return request.Content;
            foreach (var rule in request.SelectedRules)
                yield return rule?.Condition ?? throw new ArgumentException("规则条件无效。");
        }
    }

    private static bool ExceededExpanded(IEnumerable<RuleCondition> roots)
    {
        var pending = new Stack<(RuleCondition Condition, bool Duplicate)>();
        foreach (var root in roots) pending.Push((root ?? throw new ArgumentException("规则条件无效。"), false));
        var nodes = 0; var ordinaryLeaves = 0; var ordinaryScalars = 0; var legacyLeaves = 0; var legacyScalars = 0;
        while (pending.TryPop(out var item))
        {
            var current = item.Condition;
            if (current is null || current.Children is null || ++nodes > 2048) throw new ArgumentException("规则条件结构无效。");
            if (current.Type == ConditionType.FuzzyText && !item.Duplicate)
            {
                var fuzzy = current.FuzzyText ?? throw new ArgumentException("近似文字无效。");
                var count = FuzzyTextContract.ScalarCount(fuzzy);
                if (fuzzy.LegacyLikeProfile is null)
                {
                    if (++ordinaryLeaves > 64 || (ordinaryScalars += count) > 4096) return true;
                }
                else if (++legacyLeaves > 512 || (legacyScalars += count) > 32768) return true;
            }
            if (current.Children.Length > 2048 - nodes - pending.Count) throw new ArgumentException("规则条件结构无效。");
            HashSet<(FuzzyTextCondition Text, bool WholeWords)>? seen = current.Type == ConditionType.LegacyMatchedRows ? [] : null;
            foreach (var child in current.Children)
            {
                if (child is null) throw new ArgumentException("规则条件结构无效。");
                var duplicate = seen is not null && child is { Type: ConditionType.FuzzyText, FuzzyText.LegacyLikeProfile: not null } &&
                    !seen.Add((child.FuzzyText, child.WholeWords));
                pending.Push((child, duplicate));
            }
        }
        return false;
    }

    public static bool Exceeded147(ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SelectedRules is null) throw new ArgumentException("所选规则无效。");
        return Exceeded147(Roots());

        IEnumerable<RuleCondition> Roots()
        {
            if (request.Content is not null) yield return request.Content;
            foreach (var rule in request.SelectedRules)
                yield return rule?.Condition ?? throw new ArgumentException("规则条件无效。");
        }
    }

    private static bool Exceeded147(IEnumerable<RuleCondition> roots)
    {
        var pending = new Stack<(RuleCondition Condition, bool Duplicate)>();
        foreach (var root in roots) pending.Push((root ?? throw new ArgumentException("规则条件无效。"), false));
        var nodes = 0; var leaves = 0; var scalars = 0;
        while (pending.TryPop(out var item))
        {
            var condition = item.Condition;
            if (condition is null || condition.Children is null || ++nodes > 2048) throw new ArgumentException("规则条件结构无效。");
            if (condition.Type == ConditionType.FuzzyText)
            {
                var length = FuzzyTextContract.ScalarCount(condition.FuzzyText ?? throw new ArgumentException("近似文字无效。"));
                if (!item.Duplicate && (++leaves > 64 || (scalars += length) > 4096)) return true;
            }
            if (condition.Children.Length > 2048 - nodes - pending.Count) throw new ArgumentException("规则条件结构无效。");
            HashSet<(FuzzyTextCondition Text, bool WholeWords)>? seen = condition.Type == ConditionType.LegacyMatchedRows ? [] : null;
            foreach (var child in condition.Children)
            {
                if (child is null) throw new ArgumentException("规则条件结构无效。");
                var duplicate = seen is not null && child is { Type: ConditionType.FuzzyText, FuzzyText.LegacyLikeProfile: not null } &&
                    !seen.Add((child.FuzzyText, child.WholeWords));
                pending.Push((child, duplicate));
            }
        }
        return false;
    }

    private static bool Exceeded(IEnumerable<RuleCondition> roots)
    {
        var pending = new Stack<RuleCondition>();
        foreach (var root in roots) pending.Push(root ?? throw new ArgumentException("规则条件无效。"));
        var nodes = 0; var leaves = 0; var scalars = 0;
        while (pending.TryPop(out var condition))
        {
            if (condition is null || condition.Children is null || ++nodes > 2048) throw new ArgumentException("规则条件结构无效。");
            if (condition.Type == ConditionType.FuzzyText)
            {
                if (++leaves > 64) return true;
                scalars += FuzzyTextContract.ScalarCount(condition.FuzzyText ?? throw new ArgumentException("近似文字无效。"));
                if (scalars > 4096) return true;
            }
            if (condition.Children.Length > 2048 - nodes - pending.Count) throw new ArgumentException("规则条件结构无效。");
            foreach (var child in condition.Children) pending.Push(child);
        }
        return false;
    }
}
