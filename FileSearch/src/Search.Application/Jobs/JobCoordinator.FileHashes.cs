using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private readonly IFileHasher? fileHasher;

    private void EnsureHashReader(ScanRequest request)
    {
        if (FileHashResolver.Conditions(request).Length != 0 && fileHasher is null)
            throw new InvalidOperationException("文件校验组件暂不可用。");
    }

    private async Task<ResultItem> ReadFileHashesAsync(Run run, DiscoveredResource resource,
        (long Size, DateTimeOffset Modified) before)
    {
        var eligible = run.Names.Match(resource.Path, run.Cancellation.Token);
        var needsHash = run.HashRules.Select((rule, index) => rule is not null && (eligible & (1UL << index)) != 0).Any(value => value);
        if (!needsHash)
        {
            return NameRuleResult(run, resource, before, EvaluateNamesWithoutHashes(run, eligible));
        }
        FileHashRead result;
        try
        {
            result = FileHashResolver.ValidateRead(await fileHasher!.ReadAsync(resource.Path, run.HashAlgorithms.ToArray(),
                run.Cancellation.Token).ConfigureAwait(false), run.HashAlgorithms);
        }
        catch (Exception error) when (error is InvalidDataException || IsFileFailure(error))
        {
            run.Cancellation.Token.ThrowIfCancellationRequested();
            return HashUnknown(run, resource, eligible, ReadCoverage.Unreadable, error is InvalidDataException
                ? "文件校验返回的数据不完整，文件尚未确认。" : FailureMessage(error));
        }
        run.Cancellation.Token.ThrowIfCancellationRequested();
        var after = Metadata(resource.Path);
        if (before != after || result.Bytes != before.Size || result.Modified != before.Modified)
            return HashUnknown(run, resource, eligible, ReadCoverage.Partial, "读取时文件发生变化，未完成文件校验，请重新检查。");
        var matches = run.HashRules.Select((rule, index) => (eligible & (1UL << index)) != 0 &&
            (rule is null || result.Values.Any(value => rule.Algorithms.Contains(value.Algorithm) && rule.Values.Contains(value.Value)))).ToArray();
        var matched = run.Info.Request.RuleRelation == RuleRelation.All ? matches.All(value => value) : matches.Any(value => value);
        return new ResultItem
        {
            Id = StableId(resource.Path), JobId = run.Info.Id, Path = resource.Path, Size = before.Size, Modified = before.Modified,
            CreatedUtc = resource.CreatedUtc, AccessedUtc = resource.AccessedUtc,
            Match = matched ? MatchStatus.Matched : MatchStatus.NotMatched, Coverage = ReadCoverage.Complete, CountComplete = true,
            Provider = FileHashContract.Provider, SourceHash = result.Values.Single(value => value.Algorithm == FileHashAlgorithm.Sha256).Value,
            FileHashes = result.Values.Where(value => run.HashAlgorithms.Contains(value.Algorithm)).ToArray(),
            RuleResults = matches.Select((value, index) => new RuleResult(run.RuleIds[index], value ? MatchStatus.Matched : MatchStatus.NotMatched, 0, true)).ToArray()
        };
    }

    private static ResultItem HashUnknown(Run run, DiscoveredResource resource, ulong eligible, ReadCoverage coverage, string reason) =>
        PreserveNameFacts(run, Unknown(run, resource, coverage, reason), eligible);

    private static Search.Engine.MatchEvaluation EvaluateNamesWithoutHashes(Run run, ulong eligible)
    {
        var names = run.HashRules.Select((rule, index) => new Search.Engine.RuleEvaluation(
            rule is null && (eligible & (1UL << index)) != 0 ? Search.Engine.MatchDecision.Matched : Search.Engine.MatchDecision.NotMatched, 0, true)).ToArray();
        return new(CompiledRuleMatcher.Combine(names.Select(rule => rule.Decision),
            run.Info.Request.RuleRelation == RuleRelation.All), 0, [], true) { Rules = names };
    }
}
