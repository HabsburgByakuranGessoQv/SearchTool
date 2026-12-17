using Search.Contracts;
using Search.Engine;

namespace Search.Application;

/// <summary>Per-rule name predicates; a rule's name filter never becomes another rule's global filter.</summary>
internal sealed class RuleNameConditions
{
    private readonly CompiledNameCondition?[] predicates;
    private readonly bool[] fullPaths;
    internal bool[] NameOnly { get; }
    internal int Count => predicates.Length;
    internal bool HasConditions { get; }
    internal ulong AllRoots => Count == 64 ? ulong.MaxValue : (1UL << Count) - 1;

    internal RuleNameConditions(ScanRequest request)
    {
        var prefix = request.Content is null ? 0 : 1;
        predicates = new CompiledNameCondition?[request.SelectedRules.Length + prefix];
        fullPaths = new bool[predicates.Length];
        NameOnly = new bool[predicates.Length];
        for (var index = 0; index < request.SelectedRules.Length; index++)
        {
            var rule = request.SelectedRules[index];
            var root = index + prefix;
            NameOnly[root] = rule.NameOnly;
            if (rule.NameCondition is null) continue;
            fullPaths[root] = rule.NameScope == FileNameScope.FullPath;
            predicates[root] = NameConditions.Compile(rule.NameCondition, rule.NameMatchCase, fullPaths[root]);
            HasConditions = true;
        }
    }

    internal ulong Match(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!HasConditions) return AllRoots;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        return MatchParts(path, name, token);
    }

    internal ulong MatchArchiveMember(ArchiveMemberReference member, CancellationToken token)
    {
        var labels = ArchiveMemberLabels.From(member);
        return MatchParts(labels.FullName, labels.Name, token);
    }

    internal ulong MatchMailAttachment(MailAttachmentReference attachment, CancellationToken token)
    {
        var labels = MailAttachmentContract.Describe(attachment);
        return MatchParts(labels.FullPath, labels.Name, token);
    }

    internal ulong MatchParts(string fullName, string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var mask = AllRoots;
        if (!HasConditions) return mask;
        for (var index = 0; index < predicates.Length; index++)
            if (predicates[index] is { } predicate && !predicate.IsMatch(fullPaths[index] ? fullName : name, name, token))
                mask &= ~(1UL << index);
        return mask;
    }

    internal MatchStatus? Explain(ulong matched, int index) => predicates[index] is null ? null :
        (matched & (1UL << index)) != 0 ? MatchStatus.Matched : MatchStatus.NotMatched;

    internal static void ValidateCombined(ScanRequest request)
    {
        var nodes = 0; var parts = 0; var characters = 0;
        if (request.NameCondition is not null) Add(request.NameCondition);
        foreach (var rule in request.SelectedRules)
            if (rule.NameCondition is not null) Add(rule.NameCondition);

        void Add(NameCondition condition)
        {
            nodes++; parts += condition.Parts.Length;
            characters += condition.Text.Length + condition.Parts.Sum(part => part.Text.Length);
            if (nodes > NameCondition.MaximumNodes || parts > NameCondition.MaximumParts || characters > 8192)
                throw new ArgumentException("名称条件过多或文字过长，请拆成较小的规则集。");
            foreach (var child in condition.Children) Add(child);
        }
    }
}
