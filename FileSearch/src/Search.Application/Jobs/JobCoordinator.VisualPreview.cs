using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    public Task<VisualPreviewResponse> VisualPreviewAsync(VisualPreviewRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.JobId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ItemId);
        if (request.Sequence <= 0 || request.Page is < 1 or > 1000000)
            throw new ArgumentOutOfRangeException(nameof(request));
        ValidatePreviewIdentity(request.ExpectedSourceHash, request.ExpectedProvider);
        cancellationToken.ThrowIfCancellationRequested();
        var item = store.GetItem(request.JobId, request.ItemId, request.Sequence, cancellationToken)
                ?? throw new KeyNotFoundException("记录不存在，请重新选择文件。");
        RequireCompleteObservation(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (item.Coverage == ReadCoverage.Excluded)
            return Task.FromResult(new VisualPreviewResponse([], request.Page, 0, 0, 0, false,
                item.Reason ?? "此文件已排除，本次未读取。", null, null));
        if (item.IsDirectory)
            return Task.FromResult(new VisualPreviewResponse([], request.Page, 0, 0, 0, false,
                item.Reason ?? "文件夹不提供页面预览。", null, null));
        if (item.Provider == FileHashContract.Provider)
            return Task.FromResult(new VisualPreviewResponse([], request.Page, 0, 0, 0, false,
                item.Reason ?? "文件校验不提供页面预览。", item.SourceHash, item.Provider));
        return request.CurrentSource ? PreviewCurrentVisualAsync(item, request, cancellationToken)
            : reader.VisualPreviewAsync(item, request, cancellationToken);
    }

    private async Task<VisualPreviewResponse> PreviewCurrentVisualAsync(ResultItem item, VisualPreviewRequest request, CancellationToken token)
    {
        var record = SnapshotDigest(item);
        var frozen = SnapshotDigest(RequestSnapshot.Copy(GetJob(request.JobId, token).Request));
        var result = await reader.VisualPreviewAsync(item, request, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var latest = store.GetItem(request.JobId, request.ItemId, request.Sequence, token)
            ?? throw new ArgumentException("原检查记录已不可用，请重新选择。");
        RequireCompleteObservation(latest);
        if (SnapshotDigest(latest) != record ||
            SnapshotDigest(RequestSnapshot.Copy(GetJob(request.JobId, token).Request)) != frozen)
            throw new ArgumentException("文件记录已变化，请重新选择。");
        token.ThrowIfCancellationRequested();
        return result;
    }
}
