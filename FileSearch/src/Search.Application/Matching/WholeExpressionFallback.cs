using System.Collections.ObjectModel;
using Search.Contracts;

namespace Search.Application;

/// <summary>
/// Adjudicates two evaluations of the same frozen expression, not a union of
/// their words, counts or rule outcomes. This is not an enabled read mode.
/// </summary>
internal sealed class WholeExpressionFallback
{
    internal enum Origin { Converted, Raw }
    internal sealed class Observation
    {
        internal Origin Source { get; }
        internal string SourceHash { get; }
        internal string LayoutIdentity { get; }
        internal IReadOnlyList<MatchStatus> Rules { get; }
        internal MatchStatus Decision { get; }
        private readonly Guid owner;

        internal Observation(Guid owner, Origin source, string hash, string layout, MatchStatus[] rules, MatchStatus decision)
        {
            this.owner = owner; Source = source; SourceHash = hash; LayoutIdentity = layout;
            Rules = new ReadOnlyCollection<MatchStatus>(rules); Decision = decision;
        }
        internal bool BelongsTo(Guid value) => owner == value;
    }
    internal sealed record Selection(MatchStatus Decision, Observation? EvidenceSource, Observation Converted, Observation? Raw)
    {
        // No selected source means no single-source offsets/counts may be
        // published as the combined result. Branch observations remain separate.
        internal bool HasSelectedEvidence => EvidenceSource is not null;
    }

    private readonly Guid identity = Guid.NewGuid();
    private readonly int ruleCount;
    private readonly RuleRelation relation;
    private readonly bool requireFirst;

    internal WholeExpressionFallback(int ruleCount, RuleRelation relation, bool requireFirst = false)
    {
        if (ruleCount is < 1 or > 64 || !Enum.IsDefined(relation) ||
            requireFirst && (relation != RuleRelation.Any || ruleCount < 2))
            throw new ArgumentException("二次查找规则组合无效。");
        this.ruleCount = ruleCount; this.relation = relation; this.requireFirst = requireFirst;
    }

    // The owner must reuse exactly the same frozen matcher/name context for
    // both calls. This class deliberately accepts neither a mutable request
    // nor caller-supplied aggregate decisions.
    internal Observation Observe(Origin source, string sourceHash, string layoutIdentity, ReadOnlySpan<MatchStatus> rules)
    {
        if (!Enum.IsDefined(source) || !Hash(sourceHash) || !Layout(layoutIdentity) || rules.Length != ruleCount)
            throw new ArgumentException("二次查找来源或规则数量无法确认。");
        var copy = rules.ToArray();
        var decision = RuleResultLogic.Combine(copy, relation, requireFirst);
        return new(identity, source, sourceHash.ToUpperInvariant(), layoutIdentity, copy, decision);
    }

    internal bool NeedsFallback(Observation converted)
    {
        Validate(converted, Origin.Converted);
        return converted.Decision != MatchStatus.Matched;
    }

    internal Selection Select(Observation converted, Observation? raw)
    {
        Validate(converted, Origin.Converted);
        if (converted.Decision == MatchStatus.Matched)
        {
            if (raw is not null) throw new ArgumentException("正文已命中，不能再混入二次来源。");
            return new(MatchStatus.Matched, converted, converted, null);
        }
        if (raw is null)
            return new(MatchStatus.Undetermined, null, converted, null); // absent is not zero matches
        Validate(raw, Origin.Raw);
        if (!StringComparer.Ordinal.Equals(converted.SourceHash, raw.SourceHash))
            throw new InvalidDataException("两次查找不是同一份源文件，不能合并判定。");
        if (raw.Decision == MatchStatus.Matched)
            return new(MatchStatus.Matched, raw, converted, raw);
        // Apply three-valued OR only to complete expression outcomes. In
        // particular (A true/B false) and (A false/B true) never satisfy A AND B.
        var decision = converted.Decision == MatchStatus.NotMatched && raw.Decision == MatchStatus.NotMatched
            ? MatchStatus.NotMatched : MatchStatus.Undetermined;
        return new(decision, null, converted, raw);
    }

    private void Validate(Observation value, Origin expected)
    {
        if (value is null || !value.BelongsTo(identity) || value.Source != expected)
            throw new ArgumentException("二次查找观察不属于本次规则或来源阶段。");
    }
    private static bool Hash(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static bool Layout(string value) => value is { Length: 67 } &&
        (value.StartsWith("v1:", StringComparison.Ordinal) || value.StartsWith("v2:", StringComparison.Ordinal)) && Hash(value[3..]);
}
