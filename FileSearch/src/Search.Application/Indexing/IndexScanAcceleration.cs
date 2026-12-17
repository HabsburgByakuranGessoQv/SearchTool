using Search.Contracts;

namespace Search.Application.Indexing;

internal sealed record BodyIndexScanSnapshot(BodyIndexDefinition Definition, BodyIndexGeneration Generation);
internal sealed record IndexNonMatchProof(string Path, long Bytes, string SourceHash,
    ArchiveMemberReference? Archive = null, MailAttachmentReference? Attachment = null);

internal interface IIndexScanAcceleration
{
    // Only a proof of ZERO positive occurrences may bypass the ordinary matcher.
    // A false ALL predicate can still have occurrences, so it is not sufficient.
    Task<IndexNonMatchProof?> TryExcludeAsync(ScanRequest request, DiscoveredResource source, CancellationToken token);
}
