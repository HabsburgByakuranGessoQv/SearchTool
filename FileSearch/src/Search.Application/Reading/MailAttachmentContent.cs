using Search.Contracts;

namespace Search.Application;

public sealed record MailAttachmentContentResult<T>(MailAttachmentReference Member, T Value);
public sealed record MailRecoveryProof(string MessagePath, string MessageSha256);
public interface IMailRecoveryStore
{
    BatchCommitReceipt CompleteMailRecovery(string jobId, MailRecoveryProof proof);
}

public sealed record MailAttachmentInventory(string MessagePath, string MessageSha256, MailAttachmentReference[] Members, bool Partial);

/// <summary>Accesses attachments without treating their names as filesystem paths.</summary>
public interface IMailAttachmentContentReader
{
    Task<MailAttachmentInventory> InspectMailAttachmentsAsync(string path, long maximumSourceBytes,
        long maximumAttachmentBytes, CancellationToken cancellationToken);

    Task<PreviewResponse> PreviewMailAttachmentAsync(ResultItem item, PreviewRequest request, TextReadOptions options,
        CancellationToken cancellationToken);

    Task<PreviewFindResponse> FindMailAttachmentAsync(ResultItem item, PreviewFindRequest request, ScanRequest frozen,
        CancellationToken cancellationToken);

    Task<T> ReadMailAttachmentAsync<T>(MailAttachmentReference member, long maximumSourceBytes, long maximumAttachmentBytes,
        Func<Stream, CancellationToken, Task<T>> consume, CancellationToken cancellationToken);

    Task<T> ReadMailAttachmentContentAsync<T>(MailAttachmentReference member, long maximumSourceBytes, long maximumAttachmentBytes,
        TextReadOptions options, Func<ContentReadSession, CancellationToken, Task<T>> consume, CancellationToken cancellationToken);

    // Batch results remain provisional until the source and every selected item are checked.
    Task<MailAttachmentContentResult<T>[]> ReadMailAttachmentBytesAsync<T>(IReadOnlyList<MailAttachmentReference> members,
        long maximumSourceBytes, long maximumAttachmentBytes, long maximumTotalBytes,
        Func<MailAttachmentReference, Stream, CancellationToken, Task<T>> consume, CancellationToken cancellationToken);

    // Results must remain private until the whole call returns and the source has been rechecked.
    Task<MailAttachmentContentResult<T>[]> ReadMailAttachmentContentsAsync<T>(IReadOnlyList<MailAttachmentReference> members,
        long maximumSourceBytes, long maximumAttachmentBytes, long maximumTotalBytes, TextReadOptions options,
        Func<MailAttachmentReference, ContentReadSession, CancellationToken, Task<T>> consume, CancellationToken cancellationToken);
}
