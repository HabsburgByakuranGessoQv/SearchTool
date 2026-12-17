using Search.Contracts;
using System.Text.Json;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    public Task<PreviewFindResponse> FindInFileAsync(PreviewFindRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.JobId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ItemId);
        if (request.Sequence <= 0 || request.StartOffset < 0)
            throw new ArgumentOutOfRangeException(nameof(request));
        if (string.IsNullOrEmpty(request.Text) || request.Text.Length > 4096 || !PreviewLayoutContract.WellFormed(request.Text))
            throw new ArgumentException("请输入要查找的文字，最多4096个字符。", nameof(request));
        ValidatePreviewIdentity(request.ExpectedSourceHash, request.ExpectedProvider);
        PreviewFindLayoutContract.Validate(request);
        cancellationToken.ThrowIfCancellationRequested();
        var item = store.GetItem(request.JobId, request.ItemId, request.Sequence, cancellationToken)
                ?? throw new KeyNotFoundException("记录不存在，请重新选择文件。");
        if (item.ArchiveMember is not null || item.MailAttachment is not null)
            return FindArchiveAsync(item, request, cancellationToken);
        if (!request.CurrentSource) RequireCompleteObservation(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (item.Coverage == ReadCoverage.Excluded)
            return Task.FromResult(new PreviewFindResponse(null, false, false, ReadCoverage.Excluded,
                item.Reason ?? "此文件已排除，本次未读取。", null, null));
        if (item.IsDirectory)
            return Task.FromResult(new PreviewFindResponse(null, false, false, item.Coverage,
                item.Reason ?? "文件夹不提供正文查找。", null, null));
        if (item.Provider == FileHashContract.Provider)
            return Task.FromResult(new PreviewFindResponse(null, false, false, item.Coverage,
                item.Reason ?? "文件校验不提供正文查找。", item.SourceHash, item.Provider));
        return request.RequireLayout ? FindWithLayoutAsync(item, request, cancellationToken) :
            AwaitCurrentFindAsync(reader.FindAsync(item, request, ResultContentReadOptions.From(GetJob(request.JobId, cancellationToken).Request, item), cancellationToken), cancellationToken);
    }

    private static async Task<PreviewFindResponse> AwaitCurrentFindAsync(Task<PreviewFindResponse> pending, CancellationToken token)
    {
        var response = await pending.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return response;
    }

    private async Task<PreviewFindResponse> FindArchiveAsync(ResultItem item, PreviewFindRequest request, CancellationToken token)
    {
        if (item.DeferredSearch is not null && !request.CurrentSource)
            throw new InvalidOperationException("请先完成这个文件的内容统计。");
        if (item.Coverage == ReadCoverage.Excluded)
            return new(null, false, false, ReadCoverage.Excluded, item.Reason ?? "此文件已排除，本次未读取。", null, null);
        if (item.Provider == FileHashContract.Provider)
            return new(null, false, false, item.Coverage, item.Reason ?? "文件校验不提供正文查找。", item.SourceHash, item.Provider);
        var frozen = RequestSnapshot.Copy(GetJob(request.JobId, token).Request);
        var original = JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json);
        PreviewFindResponse response;
        if (item.MailAttachment is not null)
        {
            if (reader is not IMailAttachmentContentReader attachments)
                throw new NotSupportedException("当前读取组件暂不支持邮件附件查找。");
            response = await attachments.FindMailAttachmentAsync(item, request, frozen, token).ConfigureAwait(false);
        }
        else
        {
            if (reader is not IArchiveContentReader archives)
                throw new NotSupportedException("当前读取组件暂不支持压缩包内文件查找。");
            response = await archives.FindArchiveMemberAsync(item, request, frozen, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        PreviewFindLayoutContract.Validate(response, request);
        var latest = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
        if (!original.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latest, Protocol.Json)) ||
            !JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(GetJob(request.JobId, token).Request, Protocol.Json)))
            throw new ArgumentException("查找记录已变化，请重新选择。");
        token.ThrowIfCancellationRequested();
        return response;
    }

    private async Task<PreviewFindResponse> FindWithLayoutAsync(ResultItem item, PreviewFindRequest request, CancellationToken token)
    {
        var frozen = RequestSnapshot.Copy(GetJob(request.JobId, token).Request);
        var identity = new LayoutDigestIdentity(request.JobId, request.ItemId, request.Sequence, frozen) { CurrentSource = request.CurrentSource };
        var response = await reader.FindWithLayoutAsync(item, request, identity, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        PreviewFindLayoutContract.Validate(response, request);
        var latest = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
        if (!request.CurrentSource) RequireCompleteObservation(latest);
        if (request.CurrentSource && !JsonSerializer.SerializeToUtf8Bytes(item, Protocol.Json).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(latest, Protocol.Json)) ||
            latest.JobId != item.JobId || latest.Id != item.Id || latest.Sequence != item.Sequence || latest.Path != item.Path ||
            latest.Size != item.Size || latest.Modified != item.Modified || latest.Coverage != item.Coverage ||
            latest.Match != item.Match || latest.MatchCount != item.MatchCount || latest.CountComplete != item.CountComplete ||
            !latest.RuleResults.SequenceEqual(item.RuleResults) ||
            !string.Equals(latest.SourceHash, item.SourceHash, StringComparison.OrdinalIgnoreCase) || latest.Provider != item.Provider || latest.SelectedContentSource != item.SelectedContentSource)
            throw new ArgumentException("文件记录已变化，请重新选择。");
        var currentRequest = RequestSnapshot.Copy(GetJob(request.JobId, token).Request);
        if (!JsonSerializer.SerializeToUtf8Bytes(currentRequest, Protocol.Json).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json)))
            throw new ArgumentException("查找条件已变化，请重新选择。");
        token.ThrowIfCancellationRequested();
        return response;
    }

    private static void ValidatePreviewIdentity(string? sourceHash, string? provider)
    {
        if (sourceHash is null && provider is null) return;
        if (sourceHash is null || sourceHash.Length != 64 || sourceHash.Any(character => !Uri.IsHexDigit(character)) ||
            string.IsNullOrWhiteSpace(provider) || provider.Length > 128)
            throw new ArgumentException("预览内容已失效，请重新选择文件。");
    }
}
