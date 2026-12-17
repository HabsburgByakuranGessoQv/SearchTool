using System.Runtime.ExceptionServices;
using Search.Application;
using Search.Application.Indexing;
using Search.Contracts;
using Search.Infrastructure.Runtime;

namespace Search.Infrastructure.Indexing;

// Exact full-byte verification, never size/date-only freshness. This optional
// index component performs no writes and never supplies final match results.
internal sealed class LocalIndexSourceVerifier : IIndexSourceVerifier
{
    private readonly IFileHasher hasher;
    private readonly Func<string> identity;
    internal LocalIndexSourceVerifier(IFileHasher hasher, Func<string>? identity = null)
    { this.hasher = hasher ?? throw new ArgumentNullException(nameof(hasher)); this.identity = identity ?? LocalIndexSourceReader.ReadingIdentity; }

    public async Task<IndexSourceFreshness> VerifyAsync(IndexSourceEntry source, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        if (source.Coverage != IndexBodyCoverage.Complete || !source.SourceConfirmed || source.Body is null ||
            source.SourceHash is null || source.ReaderIdentity is null)
            return IndexSourceFreshness.Uncovered;
        var before = identity();
        if (!IndexCommitReceipt.Hash(before)) throw new InvalidDataException("索引读取身份无法确认。");
        if (before != source.ReaderIdentity) return IndexSourceFreshness.Changed;
        FileHashRead value;
        try { value = await hasher.ReadAsync(source.Path, [FileHashAlgorithm.Sha256], token).ConfigureAwait(false); }
        catch (Exception error)
        {
            var failure = ReaderFaultPolicy.ScanSessionFault(error);
            if (failure.Fatal is not null)
            {
                if (!ReferenceEquals(error, failure.Fatal)) ReaderFaultPolicy.NoteSessionFault(failure.Fatal, "IndexFreshnessFailure", error);
                ExceptionDispatchInfo.Capture(failure.Fatal).Throw();
            }
            if (failure.Incomplete || error.Data.Contains("ReadCleanupFailure") ||
                error is not (IOException or UnauthorizedAccessException or NotSupportedException or FormatException or TimeoutException)) throw;
            token.ThrowIfCancellationRequested();
            return IndexSourceFreshness.Unavailable;
        }
        token.ThrowIfCancellationRequested();
        if (value.Values is not { Length: 1 } || value.Values[0].Algorithm != FileHashAlgorithm.Sha256 ||
            !IndexCommitReceipt.Hash(value.Values[0].Value) || value.Bytes < 0 || value.Modified == default)
            throw new InvalidDataException("索引来源核对返回无效结果。");
        var expectedHash = source.Archive?.ContainerSha256 ?? source.Attachment?.MessageSha256 ?? source.SourceHash;
        var sizeMatches = source.Archive is not null || source.Attachment is not null || value.Bytes == source.Size;
        return value.Values[0].Value == expectedHash && sizeMatches && identity() == before
            ? IndexSourceFreshness.Current : IndexSourceFreshness.Changed;
    }
}
