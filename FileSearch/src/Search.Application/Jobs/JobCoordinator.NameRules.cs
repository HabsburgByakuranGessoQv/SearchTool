using Search.Contracts;
using Search.Engine;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private static ResultItem PreserveNameFacts(Run run, ResultItem item, ulong eligible)
    {
        if (!run.Names.HasConditions) return item;
        var rules = item.RuleResults.Select((rule, index) => (eligible & (1UL << index)) == 0
            ? rule with { Match = MatchStatus.NotMatched, MatchCount = 0, CountComplete = true }
            : run.Names.NameOnly[index] ? rule with { Match = MatchStatus.Matched, MatchCount = 0, CountComplete = true } : rule).ToArray();
        return item with
        {
            Match = run.Info.Request.RequireContentAndAnyRule
                ? RuleResultLogic.Combine(rules.Select(rule => rule.Match).ToArray(), RuleRelation.Any, requireFirst: true)
                : (MatchStatus)CompiledRuleMatcher.Combine(rules.Select(rule => (MatchDecision)rule.Match),
                    run.Info.Request.RuleRelation == RuleRelation.All),
            RuleResults = rules
        };
    }

    private static ExplainResponse ExplainNameRules(ScanRequest request, ResultItem item, CompiledRuleMatcher? matcher, CancellationToken token)
    {
        var retry = request.IsRuleTrial ? "重新试用" : "重新扫描";
        if (item.Coverage != ReadCoverage.Complete || item.MatchCount != 0 || !item.CountComplete || item.SourceHash is not null ||
            item.Locations.Length != 0 || item.FileHashes is not null || item.MetadataMatches is not null)
            return new(false, $"这条名称记录尚不能核对，请{retry}。", []);
        var names = matcher?.Names ?? new RuleNameConditions(request);
        var matched = item.ArchiveMember is { } member ? names.MatchArchiveMember(member, token) :
            item.MailAttachment is { } mail ? names.MatchMailAttachment(mail, token) : names.Match(item.Path, token);
        MatchEvaluation evaluation;
        if (matcher is not null)
        {
            var context = item.ArchiveMember is { } archive ? matcher.PrepareArchiveMember(archive, token) :
                item.MailAttachment is { } attachment ? matcher.PrepareMailAttachment(attachment, token) : matcher.Prepare(item.Path, token);
            if (item.IsDirectory) context = context with { BodyRoots = 0 };
            if (matcher.NeedsBody(context)) return new(false, $"读取结果与名称记录不一致，请{retry}。", []);
            evaluation = matcher.EvaluateEmpty(context, explain: true);
        }
        else
        {
            if (!item.IsDirectory && (request.Content is not null || request.SelectedRules.Select((rule, index) => !rule.NameOnly &&
                (matched & (1UL << (index + (request.Content is null ? 0 : 1)))) != 0).Any(value => value)))
                return new(false, $"读取结果与名称记录不一致，请{retry}。", []);
            var decisions = names.NameOnly.Select((onlyName, index) => onlyName && (matched & (1UL << index)) != 0
                ? MatchDecision.Matched : MatchDecision.NotMatched).ToArray();
            evaluation = new(CompiledRuleMatcher.Combine(decisions, request.RuleRelation == RuleRelation.All), 0, [], true)
            {
                Rules = decisions.Select(decision => new RuleEvaluation(decision, 0, true)).ToArray(),
                Explanations = decisions.Select(decision => new ConditionEvaluation(decision, [], [])).ToArray()
            };
        }
        var ids = RuleIds(request);
        if (!MatchesStoredRules(item, evaluation, ids)) return new(false, $"读取结果与名称记录不一致，请{retry}。", []);
        token.ThrowIfCancellationRequested();
        return new(false, "按扫描时记录的文件名和位置核对，未读取正文。", ExplainRules(ids, evaluation, names, matched));
    }

    private static string[] RuleIds(ScanRequest request) => (request.Content is null ? Array.Empty<string>() : [string.Empty])
        .Concat(request.SelectedRules.Select(rule => rule.Id)).ToArray();

    private static RuleExplanation[] ExplainRules(string[] ids, MatchEvaluation evaluation, RuleNameConditions names, ulong eligible) =>
        ids.Select((id, index) => new RuleExplanation(id, Map(evaluation.Explanations[index]))
        { NameMatch = names.Explain(eligible, index) }).ToArray();

    private static bool MatchesStoredRules(ResultItem item, MatchEvaluation evaluation, string[] ids, bool requireExplanations = true)
    {
        if (item.Match != (MatchStatus)evaluation.Decision || item.MatchCount != evaluation.Count || item.CountComplete != evaluation.CountComplete ||
            item.RuleResults.Length != evaluation.Rules.Count || ids.Length != evaluation.Rules.Count ||
            (requireExplanations ? ids.Length != evaluation.Explanations.Length :
                evaluation.Explanations.Length != 0 && ids.Length != evaluation.Explanations.Length)) return false;
        for (var index = 0; index < ids.Length; index++)
        {
            var original = item.RuleResults.SingleOrDefault(rule => rule.RuleId == ids[index]);
            var current = evaluation.Rules[index];
            if (original is null || original.Match != (MatchStatus)current.Decision || original.MatchCount != current.Count || original.CountComplete != current.CountComplete)
                return false;
        }
        return true;
    }
}
