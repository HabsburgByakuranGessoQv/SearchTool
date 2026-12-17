using Search.Application.Indexing;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    // Optional and disabled by default. Existing constructors and ordinary
    // discovery/matching/storage remain unchanged when it is not installed.
    internal IIndexScanAcceleration? IndexAcceleration { get; init; }

    private async Task<ResultItem?> TryIndexContainerNonMatchAsync(Run run, DiscoveredResource resource)
    {
        if (IndexAcceleration is null || run.RuleIds.Length != 1 || run.HashRules.Length != 0 ||
            resource.ArchiveMember is null && resource.MailAttachment is null) return null;
        var proof = await IndexAcceleration.TryExcludeAsync(run.Info.Request, resource, run.Cancellation.Token).ConfigureAwait(false);
        if (proof is null) return null;
        if (proof.Path != resource.Path || proof.Bytes != resource.Size || proof.Archive != resource.ArchiveMember ||
            proof.Attachment != resource.MailAttachment || proof.SourceHash is not { Length: 64 } ||
            !proof.SourceHash.All(value => value is >= '0' and <= '9' or >= 'A' and <= 'F'))
            throw new InvalidDataException("容器索引无命中依据与当前成员不一致。");
        run.Cancellation.Token.ThrowIfCancellationRequested();
        return new()
        {
            Id = StableId(resource.Path), JobId = run.Info.Id, Path = resource.Path, Size = resource.Size,
            Modified = resource.Modified, Match = MatchStatus.NotMatched, Coverage = ReadCoverage.Complete,
            MatchCount = 0, CountComplete = true, Provider = "text", SourceHash = proof.SourceHash,
            RuleResults = [new(run.RuleIds[0], MatchStatus.NotMatched, 0, true)]
        };
    }

    private async Task<ResultItem?> TryIndexNonMatchAsync(Run run, DiscoveredResource resource,
        (long Size, DateTimeOffset Modified) before)
    {
        if (IndexAcceleration is null || run.RuleIds.Length != 1) return null;
        var proof = await IndexAcceleration.TryExcludeAsync(run.Info.Request, resource, run.Cancellation.Token).ConfigureAwait(false);
        if (proof is null) return null;
        if (proof.Path != resource.Path || proof.Bytes != before.Size || proof.Archive is not null || proof.Attachment is not null || proof.SourceHash is not { Length: 64 } ||
            !proof.SourceHash.All(value => value is >= '0' and <= '9' or >= 'A' and <= 'F'))
            throw new InvalidDataException("索引返回的无命中依据与当前来源不一致。");
        run.Cancellation.Token.ThrowIfCancellationRequested();
        if (Metadata(resource.Path) != before) return null;
        // No layout was read here, so never invent a saved coordinate digest.
        // All positive/uncertain cases continue through the existing matcher,
        // encoding retries, document grouping, counts and evidence path.
        return new()
        {
            Id = StableId(resource.Path), JobId = run.Info.Id, Path = resource.Path,
            Size = before.Size, Modified = before.Modified, CreatedUtc = resource.CreatedUtc, AccessedUtc = resource.AccessedUtc,
            Match = MatchStatus.NotMatched, Coverage = ReadCoverage.Complete, MatchCount = 0, CountComplete = true,
            Provider = "text", SourceHash = proof.SourceHash,
            RuleResults = [new(run.RuleIds[0], MatchStatus.NotMatched, 0, true)]
        };
    }
}
