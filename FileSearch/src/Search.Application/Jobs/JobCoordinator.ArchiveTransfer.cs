using System.Security.Cryptography;
using System.Text.Json;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    // The destination is provisional. Its owner must discard it unless this method returns successfully.
    public async Task<ArchiveTransferReceipt> CopyArchiveMemberAsync(ArchiveTransferRequest request, Stream destination,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(destination);
        if (string.IsNullOrWhiteSpace(request.JobId) || request.JobId.Length > 256 ||
            string.IsNullOrWhiteSpace(request.ItemId) || request.ItemId.Length > 256 || request.Sequence <= 0 ||
            !destination.CanWrite)
            throw new ArgumentException("文件交接信息无效，请重新选择。");
        token.ThrowIfCancellationRequested();
        var item = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new KeyNotFoundException("原检查记录已不可用，请重新选择。");
        if (item.JobId != request.JobId || item.Id != request.ItemId || item.Sequence != request.Sequence ||
            item.IsDirectory || item.Coverage == ReadCoverage.Excluded ||
            item.ArchiveMember is null && item.MailAttachment is null || item.ArchiveMember is not null && item.MailAttachment is not null)
            throw new ArgumentException("请选择有效的内部文件。");
        var original = JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json);
        ArchiveTransferReceipt receipt;
        if (item.ArchiveMember is { } reference)
        {
            var member = ArchiveMemberContract.Copy(reference);
            if (item.Path != member.ContainerPath || item.Size != member.UncompressedSize || item.Id != ArchiveMemberContract.ResultId(member))
                throw new ArgumentException("压缩包成员信息不一致，请重新扫描。");
            if (reader is not IArchiveContentReader archives)
                throw new NotSupportedException("当前读取组件暂不支持压缩包内文件。");
            const long archiveLimit = 4L * 1024 * 1024 * 1024;
            const long memberLimit = 1024L * 1024 * 1024;
            var results = await archives.ReadArchiveMembersAsync([member], archiveLimit, memberLimit, memberLimit,
                (actual, input, cancellation) =>
                {
                    RequireArchiveMember(member, actual);
                    return TransferAsync(input, member.UncompressedSize, cancellation);
                }, token).ConfigureAwait(false);
            if (results is not [{ } result] || result.Member != member || result.Failure is not null || result.Value is null)
                throw new IOException("压缩包内文件无法读取，请检查后重试。");
            receipt = result.Value;
        }
        else
        {
            var member = MailAttachmentContract.CopyResult(item);
            if (reader is not IMailAttachmentContentReader attachments)
                throw new NotSupportedException("当前读取组件暂不支持邮件附件。");
            const long limit = 128L * 1024 * 1024;
            receipt = await attachments.ReadMailAttachmentAsync(member, limit, limit,
                (input, cancellation) => TransferAsync(input, member.DecodedSize, cancellation), token).ConfigureAwait(false);
        }
        if (item.SourceHash is { } expected &&
            !string.Equals(expected, receipt.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("文件内容与检查记录不一致，请重新扫描。");
        var latest = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
        if (!original.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latest, Protocol.Json)))
            throw new ArgumentException("文件记录已变化，请重新选择。");
        token.ThrowIfCancellationRequested();
        return receipt;

        async Task<ArchiveTransferReceipt> TransferAsync(Stream input, long expectedLength, CancellationToken cancellation)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false)) != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                if (read > expectedLength - total) throw new InvalidDataException("文件大小无法确认。");
                hash.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                total += read;
            }
            if (total != expectedLength) throw new InvalidDataException("文件读取不完整。");
            return new ArchiveTransferReceipt(total, Convert.ToHexString(hash.GetHashAndReset()));
        }
    }
}
