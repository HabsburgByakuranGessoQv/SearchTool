using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private sealed record MailHashResult(MailAttachmentReference Member, FileHashValue[] Values);

    private async Task<ResultItem[]> ReadMailAttachmentHashesAsync(Run run, IMailAttachmentContentReader attachments,
        IReadOnlyList<MailAttachmentReference> members, CancellationToken token)
    {
        var algorithms = run.HashAlgorithms.Append(FileHashAlgorithm.Sha256).Distinct().ToArray();
        const long limit = 128L * 1024 * 1024;
        var ready = new Dictionary<MailAttachmentReference, ResultItem>();
        var required = new List<MailAttachmentReference>();
        foreach (var member in members)
        {
            token.ThrowIfCancellationRequested();
            var eligible = run.Names.MatchMailAttachment(member, token);
            if (run.HashRules.Select((rule, index) => rule is not null && (eligible & (1UL << index)) != 0).Any(value => value))
                required.Add(member);
            else
            {
                var resource = new DiscoveredResource(member.MessagePath, member.DecodedSize, default);
                ready.Add(member, BindMailAttachment(NameRuleResult(run, resource, (resource.Size, resource.Modified),
                    EvaluateNamesWithoutHashes(run, eligible)), member));
            }
        }
        if (required.Count != 0)
        {
            MailAttachmentContentResult<MailHashResult>[] outcomes;
            try
            {
                var allowed = required.ToHashSet();
                outcomes = await attachments.ReadMailAttachmentBytesAsync(required, limit, limit, limit,
                    async (member, input, cancellation) =>
                    {
                        if (!allowed.Contains(member)) throw new InvalidDataException("邮件附件校验来源无法确认。");
                        return new MailHashResult(member, await ComputeInternalFileHashesAsync(input, member.DecodedSize, algorithms, cancellation).ConfigureAwait(false));
                    }, token).ConfigureAwait(false);
                if (outcomes is null || outcomes.Length != required.Count) throw new InvalidDataException("邮件附件校验结果不完整。");
                var expected = required.ToHashSet();
                foreach (var outcome in outcomes)
                {
                    if (outcome is null || outcome.Member is null || !expected.Remove(outcome.Member) || outcome.Value is null)
                        throw new InvalidDataException("邮件附件校验结果来源不一致。");
                    if (outcome.Value.Member != outcome.Member) throw new InvalidDataException("邮件附件校验结果来源不一致。");
                    var values = FileHashContract.CopyValues(outcome.Value.Values);
                    if (values.Length != algorithms.Length || algorithms.Any(algorithm => values.All(value => value.Algorithm != algorithm)))
                        throw new InvalidDataException("邮件附件校验结果不完整。");
                    var eligible = run.Names.MatchMailAttachment(outcome.Member, token);
                    var matches = run.HashRules.Select((rule, index) => (eligible & (1UL << index)) != 0 &&
                        (rule is null || values.Any(value => rule.Algorithms.Contains(value.Algorithm) && rule.Values.Contains(value.Value)))).ToArray();
                    var matched = run.Info.Request.RuleRelation == RuleRelation.All ? matches.All(value => value) : matches.Any(value => value);
                    ready.Add(outcome.Member, BindMailAttachment(new ResultItem
                    {
                        JobId = run.Info.Id, Match = matched ? MatchStatus.Matched : MatchStatus.NotMatched,
                        Coverage = ReadCoverage.Complete, CountComplete = true, Provider = FileHashContract.Provider,
                        SourceHash = values.Single(value => value.Algorithm == FileHashAlgorithm.Sha256).Value,
                        FileHashes = values.Where(value => run.HashAlgorithms.Contains(value.Algorithm)).ToArray(),
                        RuleResults = matches.Select((value, index) => new RuleResult(run.RuleIds[index],
                            value ? MatchStatus.Matched : MatchStatus.NotMatched, 0, true)).ToArray()
                    }, outcome.Member));
                }
            }
            catch (Exception error) when (error is InvalidDataException || IsFileFailure(error))
            {
                token.ThrowIfCancellationRequested();
                foreach (var member in required)
                {
                    var resource = new DiscoveredResource(member.MessagePath, member.DecodedSize, default);
                    var eligible = run.Names.MatchMailAttachment(member, token);
                    var reason = error is InvalidDataException ? "邮件附件校验来源无法确认，请重新扫描。" : FailureMessage(error);
                    ready[member] = BindMailAttachment(HashUnknown(run, resource, eligible, ReadCoverage.Unreadable, reason), member);
                }
            }
        }
        return members.Select(member => ready[member]).ToArray();
    }
}
