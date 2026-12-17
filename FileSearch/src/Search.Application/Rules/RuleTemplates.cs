using Search.Contracts;
using Search.Engine;

namespace Search.Application;

/// <summary>Copies rule templates and frozen rules without reading their external sources.</summary>
public static class RuleTemplates
{
    internal sealed class ExpandedLegacyBudget
    {
        private int leaves, scalars;
        internal void Add(FuzzyTextCondition condition)
        {
            if (++leaves > 512 || (scalars += FuzzyTextContract.ScalarCount(condition)) > 32768)
                throw new ArgumentException("旧版相似文字条件过多，请减少同时使用的条件。");
        }
    }
    public static RuleSet CopyRule(RuleSet rule, bool template = false)
        => CopyRuleExpandedLegacy(rule, template);

    public static RuleSet CopyRuleExpandedLegacy(RuleSet rule, bool template = false)
    {
        var nodes = 0; var slots = 0; var characters = 0; var fuzzyLeaves = 0; var fuzzyScalars = 0;
        return CopyRule(rule, template, ref nodes, ref slots, ref characters, ref fuzzyLeaves, ref fuzzyScalars, new ExpandedLegacyBudget());
    }

    internal static RuleSet CopyRule(RuleSet rule, bool template, ref int nodes, ref int slots, ref int characters,
        ref int fuzzyLeaves, ref int fuzzyScalars, ExpandedLegacyBudget? expandedLegacy = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (!Enum.IsDefined(rule.NameScope) || rule.NameCondition is null &&
            (rule.NameOnly || rule.NameMatchCase || rule.NameScope != FileNameScope.Name))
            throw new ArgumentException("请添加有效的名称条件，或清除不用的名称选项。");
        if (rule.NameOnly && (rule.MatchCase || !IsEmptyContent(rule.Condition)))
            throw new ArgumentException("仅名称规则不能同时保存未启用的正文条件。");
        var content = Copy(template ? ToTemplate(rule.Condition, expandedLegacy is not null) : rule.Condition, 1,
            ref nodes, ref slots, ref characters, ref fuzzyLeaves, ref fuzzyScalars, expandedLegacy);
        ReferenceFileListRules.Validate(rule with { Condition = content });
        return rule with
        {
            Condition = content,
            NameCondition = rule.NameCondition is null ? null : template ? NameConditions.ToTemplate(rule.NameCondition)
                : NameConditions.Copy(rule.NameCondition)
        };
    }

    public static void ValidateRule(RuleSet rule) => ValidateRuleExpandedLegacy(rule);

    public static void ValidateRuleExpandedLegacy(RuleSet rule)
    {
        var copied = CopyRuleExpandedLegacy(rule, template: true);
        if (!copied.NameOnly) Validate(copied.Condition, copied.MatchCase, expandedLegacy: true);
        if (copied.NameCondition is not null) NameConditions.ValidateTemplate(copied.NameCondition);
    }

    private static bool IsEmptyContent(RuleCondition? condition) => condition is
    {
        Type: ConditionType.Words, Words.Length: 0, Children.Length: 0, RequireAll: false, WholeWords: false,
        WordList: null, WordListSource: null, FileHash: null, FuzzyText: null, IncludeFileName: false, IncludeFolderPath: false,
        BodyLines: null, BodyLineByLine: false, MaximumGap: null, SeparateNearTerms: false, LegacyLineLength: null, LineRange: null, VisualPattern: null,
        LegacyRows: null
    };

    public static RuleCondition Copy(RuleCondition condition)
        => CopyExpandedLegacy(condition);

    internal static RuleCondition CopyExpandedLegacy(RuleCondition condition)
    {
        var nodes = 0; var slots = 0; var characters = 0; var fuzzyLeaves = 0; var fuzzyScalars = 0;
        return Copy(condition, 1, ref nodes, ref slots, ref characters, ref fuzzyLeaves, ref fuzzyScalars, new ExpandedLegacyBudget());
    }

    internal static RuleCondition CopyPreviousBudget(RuleCondition condition)
    {
        var nodes = 0; var slots = 0; var characters = 0; var fuzzyLeaves = 0; var fuzzyScalars = 0;
        return Copy(condition, 1, ref nodes, ref slots, ref characters, ref fuzzyLeaves, ref fuzzyScalars);
    }

    internal static RuleCondition Copy(RuleCondition condition, int depth, ref int nodes, ref int slots, ref int characters,
        ref int fuzzyLeaves, ref int fuzzyScalars, ExpandedLegacyBudget? expandedLegacy = null)
    {
        ArgumentNullException.ThrowIfNull(condition);
        if (depth > 64 || ++nodes > 2048 || !Enum.IsDefined(condition.Type) || condition.Words is null ||
            condition.Words.Length > 4096 || condition.Children is null || condition.Children.Length > 2048)
            throw new ArgumentException("规则结构无效或超过限制。");
        var legacyRows = LegacyRowCounting.Copy(condition, depth);
        if (depth != 1 && (condition.IncludeFileName || condition.IncludeFolderPath))
            throw new ArgumentException("文件名和所在位置的查找范围请在整组条件上设置。");
        if (condition.BodyLines?.IsValid() == false ||
            (condition.BodyLines is not null || condition.BodyLineByLine) && (depth != 1 || condition.Type == ConditionType.FileHash ||
            condition.IncludeFileName || condition.IncludeFolderPath))
            throw new ArgumentException("逐行判断和行范围只能用于整组正文条件，不能同时查文件名或所在位置。");
        if (condition.Type != ConditionType.Near && (condition.MaximumGap is not null || condition.SeparateNearTerms))
            throw new ArgumentException("距离只能用于词距条件。");
        if (!LegacyWordPatternContract.IsValidLineLength(condition.LegacyLineLength) ||
            condition.Type != ConditionType.LegacyWordPattern && condition.LegacyLineLength is not null)
            throw new ArgumentException("旧版长行设置只能用于词内可变文字。");
        if (condition.Type != ConditionType.LineRange && condition.LineRange is not null)
            throw new ArgumentException("分支行范围只能用于行范围条件。");
        if (condition.Type == ConditionType.VisualPattern)
        {
            if (condition.VisualPattern is null || condition.Words.Length != 0 || condition.Children.Length != 0 ||
                condition.RequireAll || condition.WholeWords || condition.WordList is not null || condition.WordListSource is not null ||
                condition.FileHash is not null || condition.FuzzyText is not null || condition.IncludeFileName || condition.IncludeFolderPath)
                throw new ArgumentException("可视样式只能用于正文，并且只能包含一组有效片段。");
            var pattern = VisualPatternContract.Copy(condition.VisualPattern);
            characters += pattern.Parts.Sum(part => part.Text.Length);
            if (++slots > 4096 || characters > 1048576) throw new ArgumentException("规则词语数量或总长度超过限制。");
            return condition with { VisualPattern = pattern, Words = [], Children = [] };
        }
        if (condition.VisualPattern is not null) throw new ArgumentException("样式只能用于可视样式条件。");
        slots += condition.Words.Length;
        if (slots > 4096) throw new ArgumentException("规则词语数量超过限制。");
        foreach (var word in condition.Words)
        {
            if (word is null || word.Length > 4096) throw new ArgumentException("规则词语无效或过长。");
            characters += word.Length;
            if (characters > 1048576) throw new ArgumentException("规则词语总长度超过限制。");
        }
        if (condition.Type == ConditionType.FuzzyText)
        {
            if (condition.FuzzyText is null || condition.Words.Length != 0 || condition.Children.Length != 0 || condition.RequireAll ||
                condition.WordList is not null || condition.WordListSource is not null || condition.FileHash is not null)
                throw new ArgumentException("近似文字只能包含一段文字、相似程度和完整词语选项，不能同时保存其他条件数据。");
            var fuzzy = FuzzyTextContract.Copy(condition.FuzzyText);
            if (fuzzy.LegacyLikeProfile is not null && condition.WholeWords)
                throw new ArgumentException("旧版相似文字已按原方式判断词语，请取消完整词语选项。");
            if (expandedLegacy is not null && fuzzy.LegacyLikeProfile is not null) expandedLegacy.Add(fuzzy);
            else
            {
                fuzzyScalars += FuzzyTextContract.ScalarCount(fuzzy);
                if (++fuzzyLeaves > 64 || fuzzyScalars > 4096)
                    throw new ArgumentException("近似文字最多64组、合计最多4096个字符；同一旧词表中直接重复的旧版相似词只算一次。同一次查找中的各规则集合并计算，请减少同时使用的条件。");
            }
            if (++slots > 4096 || (characters += fuzzy.Text.Length) > 1048576)
                throw new ArgumentException("规则词语数量或总长度超过限制。");
            return condition with { FuzzyText = fuzzy, Words = [], Children = [] };
        }
        if (condition.FuzzyText is not null) throw new ArgumentException("近似文字数据只能用于近似文字条件。");
        if (condition.Type == ConditionType.FileHash)
        {
            if (depth != 1 || condition.FileHash is null || condition.Words.Length != 0 || condition.Children.Length != 0 ||
                condition.RequireAll || condition.WholeWords || condition.WordList is not null || condition.WordListSource is not null ||
                condition.IncludeFileName || condition.IncludeFolderPath)
                throw new ArgumentException("文件校验必须单独作为一组条件，不能与正文条件嵌套。");
            var hash = FileHashContract.Copy(condition.FileHash);
            slots += hash.Values.Length;
            characters += hash.Values.Sum(value => value.Length);
            if (slots > 4096 || characters > 1048576) throw new ArgumentException("文件校验条件超过数量或长度限制。");
            return condition with { Words = [], Children = [], FileHash = hash };
        }
        if (condition.FileHash is not null) throw new ArgumentException("文件校验数据只能用于文件校验条件。");
        if (condition.Type == ConditionType.LineRange)
        {
            if (condition.LineRange?.IsValid() != true || condition.Children.Length != 1 || condition.Words.Length != 0 ||
                condition.RequireAll || condition.WholeWords || condition.WordList is not null || condition.WordListSource is not null ||
                condition.IncludeFileName || condition.IncludeFolderPath)
                throw new ArgumentException("请为限定正文行的分支填写有效范围和一组条件。");
        }
        else if (condition.Type == ConditionType.Near)
        {
            if (condition.Words.Length != 2 || condition.Words.Any(word => !NearConditionContract.IsValidTerm(word)) ||
                !NearConditionContract.IsValidGap(condition.MaximumGap) || condition.Children.Length != 0 || condition.RequireAll ||
                condition.WordList is not null || condition.WordListSource is not null || condition.IncludeFileName || condition.IncludeFolderPath)
                throw new ArgumentException("请填写两段单行文字和有效的距离。");
        }
        else if (condition.Type == ConditionType.Words)
        {
            if (condition.Children.Length != 0) throw new ArgumentException("词语条件不能同时包含子条件。");
        }
        else if (condition.Type == ConditionType.LegacyWordPattern)
        {
            if (condition.Words is not [var pattern] || !LegacyWordPatternContract.IsValid(pattern) ||
                condition.Children.Length != 0 || condition.RequireAll || condition.WholeWords || condition.WordList is not null)
                throw new ArgumentException("词内可变文字条件无效。");
        }
        else if (condition.Type is not (ConditionType.WordList or ConditionType.LegacyMatchedRows) && (condition.Words.Length != 0 || condition.RequireAll ||
            condition.WholeWords || condition.Children.Length == 0 || condition.Type == ConditionType.Not && condition.Children.Length != 1))
            throw new ArgumentException("请为条件组添加有效条件；“不满足”组只能包含一个条件。");

        WordListReference? reference = null;
        WordListSnapshot? source = null;
        if (condition.WordList is { } supplied)
        {
            reference = WordListContract.CopyReference(supplied);
            if (condition.Type == ConditionType.WordList)
            {
                if (condition.Words.Length != 0 || condition.Children.Length != 0 || condition.WordListSource is not null)
                    throw InvalidSource();
            }
            else
            {
                if (condition.Type != ConditionType.Words || condition.Children.Length != 0 || condition.WordListSource is null)
                    throw InvalidSource();
                source = WordListContract.CopySnapshot(condition.WordListSource, reference);
                if (source.Entries != condition.Words.Length) throw InvalidSource();
            }
        }
        else if (condition.Type == ConditionType.WordList || condition.WordListSource is not null) throw InvalidSource();

        var children = new RuleCondition[condition.Children.Length];
        var repeatedLegacyLike = condition.Type == ConditionType.LegacyMatchedRows
            ? new HashSet<(FuzzyTextCondition Text, bool WholeWords)>() : null;
        for (var i = 0; i < children.Length; i++)
        {
            var child = condition.Children[i];
            if (repeatedLegacyLike is not null && child is { Type: ConditionType.FuzzyText, FuzzyText.LegacyLikeProfile: not null } &&
                !repeatedLegacyLike.Add((child.FuzzyText, child.WholeWords)))
            {
                var repeatedLeaves = 0; var repeatedScalars = 0;
                children[i] = Copy(child, depth + 1, ref nodes, ref slots, ref characters, ref repeatedLeaves, ref repeatedScalars,
                    expandedLegacy is null ? null : new ExpandedLegacyBudget());
            }
            else children[i] = Copy(child, depth + 1, ref nodes, ref slots, ref characters, ref fuzzyLeaves, ref fuzzyScalars, expandedLegacy);
        }
        return condition with { Words = condition.Words.ToArray(), Children = children, WordList = reference, WordListSource = source,
            LegacyRows = legacyRows };
    }

    public static RuleCondition ToTemplate(RuleCondition condition) => RestoreReference(Copy(condition));

    internal static RuleCondition ToTemplate(RuleCondition condition, bool expandedLegacy) =>
        RestoreReference(expandedLegacy ? CopyExpandedLegacy(condition) : CopyPreviousBudget(condition));

    private static RuleCondition RestoreReference(RuleCondition condition)
    {
        if (condition.FileHash is { } fileHash)
        {
            var template = FileHashContract.Copy(fileHash, template: true);
            if (template.Reference is { } hashReference)
                template = template with { Reference = hashReference with { PreviewSha256 = fileHash.Snapshot?.Sha256 ?? hashReference.PreviewSha256 } };
            return condition with { FileHash = template };
        }
        if (condition.WordList is { } reference)
            return condition with
            {
                Type = ConditionType.WordList, Words = [], Children = [], WordListSource = null,
                WordList = reference with { PreviewSha256 = condition.WordListSource?.Sha256 ?? reference.PreviewSha256 }
            };
        return condition with { Children = condition.Children.Select(RestoreReference).ToArray() };
    }

    public static void Validate(RuleCondition condition, bool matchCase) => Validate(condition, matchCase, expandedLegacy: true);

    internal static void Validate(RuleCondition condition, bool matchCase, bool expandedLegacy)
    {
        ArgumentNullException.ThrowIfNull(condition);
        if (condition.Type == ConditionType.FileHash) { _ = expandedLegacy ? CopyExpandedLegacy(condition) : CopyPreviousBudget(condition); return; }
        if (ToValidationEngine(condition, expandedLegacy) is { } ordinary)
            _ = CompiledCondition.CompileMany([new(ordinary, matchCase)], false, null, allowExpandedLegacy: expandedLegacy);
    }

    public static Condition ToEngine(RuleCondition condition)
        => ToEngine(condition, expandedLegacy: true);

    internal static Condition ToEngine(RuleCondition condition, bool expandedLegacy)
    {
        var copied = expandedLegacy ? CopyExpandedLegacy(condition) : CopyPreviousBudget(condition);
        // Only the rule-aware matcher may translate this discriminator: a bare engine
        // caller would otherwise silently return the historical positive-span count.
        if (copied.Type == ConditionType.LegacyMatchedRows)
            throw new ArgumentException("旧词表逐行计数必须通过完整规则匹配器执行，不能作为普通正文条件运行。");
        return Convert(copied);
    }

    // Source leaves are checked structurally here; known literal and fuzzy leaves consume preflight budgets.
    internal static Condition? ToValidationEngine(RuleCondition condition, bool expandedLegacy = true) =>
        Ordinary(expandedLegacy ? CopyExpandedLegacy(condition) : CopyPreviousBudget(condition));

    private static Condition? Ordinary(RuleCondition condition)
    {
        if (condition.Type == ConditionType.FileHash) return null;
        if (condition.WordList is not null) return null;
        if (condition.Type is ConditionType.Words or ConditionType.FuzzyText or ConditionType.LegacyWordPattern or ConditionType.Near
            or ConditionType.VisualPattern) return Convert(condition);
        var children = condition.Children.Select(Ordinary).OfType<Condition>().ToArray();
        return children.Length == 0 ? null : new(condition.Type == ConditionType.LegacyMatchedRows
            ? condition.RequireAll ? ConditionKind.All : ConditionKind.Any : Kind(condition.Type), [], children)
        {
            BodyLines = Lines(condition.BodyLines), BodyLineByLine = condition.BodyLineByLine, LineRange = Lines(condition.LineRange)
        };
    }

    private static Condition Convert(RuleCondition condition)
    {
        if (condition.Type == ConditionType.FileHash)
            throw new ArgumentException("文件校验使用原始字节，不能作为正文词语条件。");
        if (condition.Type == ConditionType.WordList)
            throw new ArgumentException("请先读取词表，再开始扫描。");
        var fuzzy = condition.FuzzyText;
        return new(Kind(condition.Type), condition.Words,
            condition.Children.Select(Convert).ToArray(), condition.RequireAll, condition.WholeWords,
            fuzzy is null ? null : new FuzzyTextPattern(fuzzy.Text, FuzzyTextContract.EffectiveEdits(fuzzy)) { LegacyLikeProfile = fuzzy.LegacyLikeProfile })
            {
                BodyLines = Lines(condition.BodyLines), BodyLineByLine = condition.BodyLineByLine,
                MaximumGap = condition.MaximumGap, SeparateNearTerms = condition.SeparateNearTerms, LineRange = Lines(condition.LineRange),
                LegacyLineLength = condition.LegacyLineLength,
                VisualPattern = condition.VisualPattern is { } visual ? VisualPatternCompiler.Compile(visual) : null
            };
    }

    private static BodyLineRange? Lines(ContentLineRange? lines) => lines is null ? null : new(lines.First, lines.Last);

    private static ConditionKind Kind(ConditionType type) => type switch
    {
        ConditionType.Words => ConditionKind.Words,
        ConditionType.All => ConditionKind.All,
        ConditionType.Any => ConditionKind.Any,
        ConditionType.Not => ConditionKind.Not,
        ConditionType.FuzzyText => ConditionKind.FuzzyText,
        ConditionType.LegacyWordPattern => ConditionKind.LegacyWordPattern,
        ConditionType.Near => ConditionKind.Near,
        ConditionType.LineRange => ConditionKind.LineRange,
        ConditionType.VisualPattern => ConditionKind.VisualPattern,
        _ => throw new ArgumentException("正文条件类型无效。")
    };

    private static ArgumentException InvalidSource() => new("词表条件与来源记录不一致，请重新选择词表。");
}
