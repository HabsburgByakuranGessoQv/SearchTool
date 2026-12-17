using System.Globalization;
using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader : IMailAttachmentContentReader
{
    internal Action<string>? MailAttachmentStagedForChecks { get; set; }

    Task<MailAttachmentInventory> IMailAttachmentContentReader.InspectMailAttachmentsAsync(string path, long maximumSourceBytes,
        long maximumAttachmentBytes, CancellationToken cancellationToken) =>
        ListMailAttachmentsAsync(path, maximumSourceBytes, maximumAttachmentBytes, cancellationToken);

    async Task<PreviewResponse> IMailAttachmentContentReader.PreviewMailAttachmentAsync(ResultItem item, PreviewRequest request,
        TextReadOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(options.Encoding) || !Enum.IsDefined(options.LineEndings)) throw new ArgumentOutOfRangeException(nameof(options));
        PreviewLayoutContract.Validate(request);
        if (request.Offset < 0 || request.Characters is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(request));
        ValidateExpectedIdentity(request.ExpectedSourceHash, request.ExpectedProvider);
        if (request.ExpectedLayoutHash is not null || request.JobId != item.JobId || request.ItemId != item.Id ||
            request.Sequence is { } sequence && sequence != item.Sequence)
            throw new ArgumentException("邮件附件预览信息无效。");
        var member = MailAttachmentContract.CopyResult(item);
        const long limit = 128L * 1024 * 1024;
        return await WithMailAttachmentAsync(member, limit, limit, async (stream, token) =>
        {
            if (stream is not FileStream file) throw new InvalidDataException("邮件附件读取结果无效。");
            var stamp = SourceStamp.Read(file.Name);
            var proxy = item with { MailAttachment = null, Path = file.Name, Size = member.DecodedSize,
                Modified = new DateTimeOffset(stamp.Modified, TimeSpan.Zero) };
            var observation = new PreviewObservation { Before = stamp };
            var session = await OpenCoreAsync(file.Name, null, prepareObservation: false, token, options: options,
                extensionOverride: VirtualEntryExtension(member.Name)).ConfigureAwait(false);
            var response = await WithAsyncDisposableAsync(session, token, () =>
                PreviewCoreAsync(proxy, request, token, observation, stagedSession: session, options: options)).ConfigureAwait(false);
            return DocumentRecord.IsDocument(item.Provider) &&
                !(request.BindContentIdentity && response.ContentStatus == PreviewContentStatus.Unavailable)
                ? response with { Locations = item.Locations.Take(200).ToArray() } : response;
        }, cancellationToken).ConfigureAwait(false);
    }

    async Task<PreviewFindResponse> IMailAttachmentContentReader.FindMailAttachmentAsync(ResultItem item, PreviewFindRequest request,
        ScanRequest frozen, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(frozen);
        ValidateFindRequest(request);
        PreviewFindLayoutContract.Validate(request);
        if (request.JobId != item.JobId || request.ItemId != item.Id || request.Sequence != item.Sequence)
            throw new ArgumentException("邮件附件查找信息无效。");
        var member = MailAttachmentContract.CopyResult(item);
        var options = ResultContentReadOptions.From(frozen, item);
        var identity = request.RequireLayout
            ? new LayoutDigestIdentity(request.JobId, request.ItemId, request.Sequence, frozen) { CurrentSource = request.CurrentSource }
            : null;
        const long limit = 128L * 1024 * 1024;
        var response = await WithMailAttachmentAsync(member, limit, limit, async (stream, token) =>
        {
            if (stream is not FileStream file) throw new InvalidDataException("邮件附件读取结果无效。");
            var stamp = SourceStamp.Read(file.Name);
            var proxy = item with { MailAttachment = null, Path = file.Name, Size = member.DecodedSize,
                Modified = new DateTimeOffset(stamp.Modified, TimeSpan.Zero) };
            return await FindCoreAsync(proxy, request, identity, options, token,
                () => OpenCoreAsync(file.Name, null, prepareObservation: false, token, options: options,
                    extensionOverride: VirtualEntryExtension(member.Name))).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        PreviewFindLayoutContract.Validate(response, request);
        return response;
    }

    Task<T> IMailAttachmentContentReader.ReadMailAttachmentAsync<T>(MailAttachmentReference member, long maximumSourceBytes,
        long maximumAttachmentBytes, Func<Stream, CancellationToken, Task<T>> consume, CancellationToken cancellationToken) =>
        WithMailAttachmentAsync(member, maximumSourceBytes, maximumAttachmentBytes, consume, cancellationToken);

    Task<T> IMailAttachmentContentReader.ReadMailAttachmentContentAsync<T>(MailAttachmentReference member, long maximumSourceBytes,
        long maximumAttachmentBytes, TextReadOptions options, Func<ContentReadSession, CancellationToken, Task<T>> consume,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(consume);
        if (!Enum.IsDefined(options.Encoding) || !Enum.IsDefined(options.LineEndings)) throw new ArgumentOutOfRangeException(nameof(options));
        var checkedMember = MailAttachmentContract.Copy(member);
        return WithMailAttachmentAsync(checkedMember, maximumSourceBytes, maximumAttachmentBytes, async (stream, token) =>
        {
            if (stream is not FileStream file) throw new InvalidDataException("邮件附件读取结果无效。");
            var session = await OpenCoreAsync(file.Name, null, prepareObservation: false, token, options: options,
                extensionOverride: VirtualEntryExtension(checkedMember.Name)).ConfigureAwait(false);
            return await WithAsyncDisposableAsync(session, token, () => consume(session, token)).ConfigureAwait(false);
        }, cancellationToken);
    }

    Task<MailAttachmentContentResult<T>[]> IMailAttachmentContentReader.ReadMailAttachmentContentsAsync<T>(
        IReadOnlyList<MailAttachmentReference> references, long maximumSourceBytes, long maximumAttachmentBytes, long maximumTotalBytes,
        TextReadOptions options, Func<MailAttachmentReference, ContentReadSession, CancellationToken, Task<T>> consume, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(consume);
        if (!Enum.IsDefined(options.Encoding) || !Enum.IsDefined(options.LineEndings)) throw new ArgumentOutOfRangeException(nameof(options));
        return ((IMailAttachmentContentReader)this).ReadMailAttachmentBytesAsync(references, maximumSourceBytes, maximumAttachmentBytes,
            maximumTotalBytes, async (member, stream, token) =>
            {
                if (stream is not FileStream file) throw new InvalidDataException("邮件附件读取结果无效。");
                var session = await OpenCoreAsync(file.Name, null, prepareObservation: false, token, options: options,
                    extensionOverride: VirtualEntryExtension(member.Name)).ConfigureAwait(false);
                return await WithAsyncDisposableAsync(session, token, () => consume(member, session, token)).ConfigureAwait(false);
            }, cancellationToken);
    }

    Task<MailAttachmentContentResult<T>[]> IMailAttachmentContentReader.ReadMailAttachmentBytesAsync<T>(
        IReadOnlyList<MailAttachmentReference> references, long maximumSourceBytes, long maximumAttachmentBytes, long maximumTotalBytes,
        Func<MailAttachmentReference, Stream, CancellationToken, Task<T>> consume, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(references); ArgumentNullException.ThrowIfNull(consume);
        ValidateMailLimits(maximumSourceBytes, maximumAttachmentBytes);
        if (maximumTotalBytes is < 1 or > 134217728 || references.Count is < 1 or > MailAttachmentContract.MaximumParts)
            throw new ArgumentOutOfRangeException(nameof(references));
        var members = references.Select(MailAttachmentContract.Copy).OrderBy(member => member.PartIndex).ToArray();
        var first = members[0];
        if (members.Any(member => member.PartIndex >= MailAttachmentContract.PartIndexLimit(member.MessagePath) || member.DecodedSize > maximumAttachmentBytes ||
                !string.Equals(member.MessagePath, first.MessagePath, StringComparison.Ordinal) ||
                !string.Equals(member.MessageSha256, first.MessageSha256, StringComparison.Ordinal)) ||
            members.Select(member => member.PartIndex).Distinct().Count() != members.Length)
            throw new ArgumentException("附件必须属于同一封邮件且不能重复。", nameof(references));
        var indices = string.Join(",", members.Select(member => member.PartIndex.ToString(CultureInfo.InvariantCulture)));
        return RunArchiveAsync(first.MessagePath, maximumSourceBytes, first.MessageSha256, "batch", indices, maximumAttachmentBytes,
            maximumTotalBytes, async (root, requestId, _, _, scratch) =>
            {
                var entries = MailAttachmentWorkerProtocol.ReadBatch(root, requestId, members, maximumAttachmentBytes, maximumTotalBytes);
                var results = new List<MailAttachmentContentResult<T>>(entries.Length);
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var path = Path.Combine(scratch, entry.File);
                    var attributes = File.GetAttributes(path);
                    if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new InvalidDataException("邮件附件读取结果无效。");
                    var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var value = await WithAsyncDisposableAsync(stream, cancellationToken, async () =>
                    {
                        if (stream.Length != entry.Member.DecodedSize) throw new InvalidDataException("邮件附件读取结果不完整。");
                        return await consume(entry.Member, stream, cancellationToken).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    results.Add(new(entry.Member, value));
                }
                return results.ToArray();
            }, cancellationToken, mail: true);
    }

    internal Task<MailAttachmentInventory> ListMailAttachmentsAsync(string sourcePath, long maximumSourceBytes,
        long maximumAttachmentBytes, CancellationToken cancellationToken)
    {
        ValidateMailLimits(maximumSourceBytes, maximumAttachmentBytes);
        return RunArchiveAsync(sourcePath, maximumSourceBytes, null, "list", "-1", maximumAttachmentBytes, null,
            (root, requestId, hash, path, _) =>
            {
                var listing = MailAttachmentWorkerProtocol.ReadListing(root, requestId, hash, maximumAttachmentBytes, path);
                var members = listing.Entries.Select(entry => MailAttachmentContract.Copy(new MailAttachmentReference { MessagePath = path, MessageSha256 = hash,
                    PartIndex = entry.Index, Name = entry.Name, DecodedSize = entry.Size })).ToArray();
                return Task.FromResult(new MailAttachmentInventory(path, hash, members, listing.Partial));
            }, cancellationToken, mail: true);
    }

    internal Task<T> WithMailAttachmentAsync<T>(MailAttachmentReference reference, long maximumSourceBytes,
        long maximumAttachmentBytes, Func<Stream, CancellationToken, Task<T>> consume, CancellationToken cancellationToken)
    {
        var member = MailAttachmentContract.Copy(reference);
        ArgumentNullException.ThrowIfNull(consume);
        ValidateMailLimits(maximumSourceBytes, maximumAttachmentBytes);
        if (member.PartIndex >= MailAttachmentContract.PartIndexLimit(member.MessagePath) || member.DecodedSize > maximumAttachmentBytes)
            throw new ArgumentOutOfRangeException(nameof(reference));
        return RunArchiveAsync(member.MessagePath, maximumSourceBytes, member.MessageSha256, "extract",
            member.PartIndex.ToString(CultureInfo.InvariantCulture), maximumAttachmentBytes, null,
            async (root, requestId, _, _, scratch) =>
            {
                var name = MailAttachmentWorkerProtocol.ReadExtractedFile(root, requestId, member, maximumAttachmentBytes);
                var path = Path.Combine(scratch, name);
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException("邮件附件读取结果无效。");
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                return await WithAsyncDisposableAsync(stream, cancellationToken, async () =>
                {
                    if (stream.Length != member.DecodedSize) throw new InvalidDataException("邮件附件读取结果不完整。");
                    return await consume(stream, cancellationToken).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }, cancellationToken, mail: true);
    }

    private static void ValidateMailLimits(long source, long attachment)
    {
        if (source is < 1 or > 134217728 || attachment is < 1 or > 134217728)
            throw new ArgumentOutOfRangeException(nameof(source));
    }
}
