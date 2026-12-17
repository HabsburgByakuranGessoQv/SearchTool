using Search.Contracts;
using Search.Engine;
using ContractSource = Search.Contracts.MatchSource;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private static MetadataMatchEvidence? MetadataEvidence(MatchEvaluation evaluation, Run run, ResultItem item, int characters)
    {
        if (evaluation.MetadataSources == Search.Engine.MatchSource.None) return null;
        var locations = new List<MetadataMatchLocation>();
        foreach (var hit in evaluation.MetadataOccurrences)
        {
            var ids = hit.RuleIndexes.Select(index => run.RuleIds[index]).ToArray();
            var length = hit.Word.Length + ids.Sum(id => id.Length);
            if (length > 32768 - characters) continue;
            locations.Add(new((ContractSource)(int)hit.Source, hit.Offset, hit.Length, hit.Word) { RuleIds = ids });
            characters += length;
        }
        return MetadataMatchContract.Copy(new()
        {
            Sources = (ContractSource)(int)evaluation.MetadataSources, Locations = locations.ToArray()
        }, item, run.Info.Request);
    }

    private async Task<ResultItem> ReadMetadataAfterFailureAsync(Run run, DiscoveredResource resource,
        (long Size, DateTimeOffset Modified) before, RuleMatchContext context, Exception error, ArchiveMemberReference? archive = null, MailAttachmentReference? mail = null)
    {
        run.Cancellation.Token.ThrowIfCancellationRequested();
        try
        {
            if (archive is null && mail is null && Metadata(resource.Path) != before)
                return PreserveNameFacts(run, Unknown(run, resource, ReadCoverage.Partial, ResultItem.ChangedDuringReadReason), context.NameRoots);
        }
        catch (Exception metadataError) when (IsFileFailure(metadataError))
        {
            return PreserveNameFacts(run, Unknown(run, resource, ReadCoverage.Unreadable, FailureMessage(metadataError)), context.NameRoots);
        }
        // Metadata can prove presence, while the unread body must still leave absence undecided.
        var matcher = run.Matcher!;
        var evaluation = await matcher.EvaluateAsync(TextReader.Null, context, complete: false, maxEvidence: 200,
            cancellationToken: run.Cancellation.Token).ConfigureAwait(false);
        var item = new ResultItem
        {
            Id = StableId(resource.Path), JobId = run.Info.Id, Path = resource.Path, Size = before.Size, Modified = before.Modified,
            CreatedUtc = resource.CreatedUtc, AccessedUtc = resource.AccessedUtc,
            Match = (MatchStatus)evaluation.Decision, Coverage = ReadCoverage.Unreadable, MatchCount = 0, CountComplete = false,
            Reason = FailureMessage(error), Provider = "未读取正文",
            RuleResults = evaluation.Rules.Select((rule, index) => new RuleResult(run.RuleIds[index], (MatchStatus)rule.Decision, 0, rule.CountComplete)).ToArray()
        };
        if (archive is not null) item = BindMember(item, archive, resource.Modified);
        if (mail is not null) item = BindMailAttachment(item, mail);
        return item with { MetadataMatches = MetadataEvidence(evaluation, run, item, 0) };
    }
}
