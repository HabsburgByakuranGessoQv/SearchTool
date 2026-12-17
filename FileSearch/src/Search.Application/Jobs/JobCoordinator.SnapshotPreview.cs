using Search.Contracts;

namespace Search.Application;

// The host-owned wrapper reuses this slot across short-lived requests and disposes it on shutdown.
public sealed partial class JobCoordinator
{
    internal async Task<PreviewFindResponse?> FindInSnapshotAsync(DocumentSnapshotSlot slot,
        SnapshotNavigationHandle handle, PreviewFindRequest request, CancellationToken token = default)
    {
        PreviewFindLayoutContract.Validate(request);
        ArgumentNullException.ThrowIfNull(handle);
        token.ThrowIfCancellationRequested();
        if (request.CurrentSource) return null;
        if (!request.RequireLayout || !reader.SupportsSnapshotFind) return null;
        var identity = handle.Identity;
        ValidateSnapshotSelection(handle, request.JobId, request.ItemId, request.Sequence,
            request.ExpectedSourceHash, request.ExpectedProvider);
        return await UseSnapshotPreviewAsync(slot, handle, async (session, frozen, cancellation) =>
        {
            // Find layout has no rule id even when the captured navigation had one.
            var findIdentity = new LayoutDigestIdentity(identity.JobId, identity.ItemId, identity.Sequence, frozen);
            var result = await reader.FindInSnapshotAsync(session, request, findIdentity, cancellation).ConfigureAwait(false);
            PreviewFindLayoutContract.Validate(result, request);
            return result;
        }, token).ConfigureAwait(false);
    }

    internal async Task<PreviewResponse?> PreviewSnapshotAsync(DocumentSnapshotSlot slot,
        SnapshotNavigationHandle handle, PreviewRequest request, CancellationToken token = default)
    {
        PreviewLayoutContract.Validate(request);
        ArgumentNullException.ThrowIfNull(handle);
        token.ThrowIfCancellationRequested();
        if (request.CurrentSource || request.CurrentRules) return null;
        if (request.ExpectedLayoutHash is null) return null;
        var identity = handle.Identity;
        ValidateSnapshotSelection(handle, request.JobId, request.ItemId, request.Sequence!.Value,
            request.ExpectedSourceHash, request.ExpectedProvider);
        if (!request.FindLayout && request.LayoutRuleId != identity.RuleId)
            throw new ArgumentException("文件位置已变化，请重新查看。");
        return await UseSnapshotPreviewAsync(slot, handle, async (session, frozen, cancellation) =>
        {
            var layoutIdentity = new HitNavigationRequest(identity.JobId, identity.ItemId, identity.Sequence,
                identity.SourceHash, identity.Provider, request.LayoutRuleId, null, false,
                ExpectedLayoutHash: request.ExpectedLayoutHash);
            PreviewResponse response;
            try
            {
                var excerpt = await VerifiedLayoutExcerpt.ReadAsync(session, request, layoutIdentity, frozen, cancellation).ConfigureAwait(false);
                response = new PreviewResponse(excerpt.Text, excerpt.Offset, excerpt.HasMore, false,
                    identity.Reason, [], excerpt.LayoutHash, identity.Coverage) { ContentStatus = session.ContentStatus };
            }
            catch (PreviewLayoutChangedException)
            {
                cancellation.ThrowIfCancellationRequested();
                response = new PreviewResponse("", request.Offset, false, false, "读取结果已变化，请重新查看。", [], LayoutChanged: true) { ContentStatus = PreviewContentStatus.Unavailable };
            }
            PreviewLayoutContract.Validate(response, request);
            return response;
        }, token).ConfigureAwait(false);
    }

    private static void ValidateSnapshotSelection(SnapshotNavigationHandle handle, string job, string item, long sequence,
        string? expectedSource, string? expectedProvider)
    {
        ArgumentNullException.ThrowIfNull(handle);
        var identity = handle.Identity;
        if (handle.Owner != identity.OwnerId || job != identity.JobId || item != identity.ItemId || sequence != identity.Sequence ||
            expectedSource is not null && (!string.Equals(expectedSource, identity.SourceHash, StringComparison.OrdinalIgnoreCase) ||
                expectedProvider != identity.Provider))
            throw new ArgumentException("文件位置已变化，请重新查看。");
    }

    private async Task<T?> UseSnapshotPreviewAsync<T>(DocumentSnapshotSlot slot, SnapshotNavigationHandle handle,
        Func<ContentReadSession, ScanRequest, CancellationToken, Task<T>> operation, CancellationToken token) where T : class
    {
        ArgumentNullException.ThrowIfNull(slot);
        token.ThrowIfCancellationRequested();
        var identity = handle.Identity;
        if (!slot.HasCurrent(handle.Owner, handle.Ticket, identity)) return null;
        ResultItem item;
        ScanRequest frozen;
        try
        {
            item = store.GetItem(identity.JobId, identity.ItemId, identity.Sequence, token)
                ?? throw new KeyNotFoundException("记录不存在，请重新选择文件。");
            frozen = RequestSnapshot.Copy(GetJob(identity.JobId, token).Request);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            slot.Abandon(handle.Owner, handle.Ticket, identity);
            throw;
        }
        async Task<bool> Verify(DocumentSnapshotSlot.Identity current, CancellationToken cancellation)
        {
            try { return await VerifySnapshotSourceAsync(item, current.SourceHash, handle.RecordDigest, handle.RequestDigest, cancellation).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                slot.Abandon(handle.Owner, handle.Ticket, identity);
                throw;
            }
        }
        try
        {
            var result = await slot.UseAsync(handle.Owner, handle.Ticket, identity, Verify, async (session, cancellation) =>
            {
                var value = await operation(session, frozen, cancellation).ConfigureAwait(false);
                if (!await Verify(identity, cancellation).ConfigureAwait(false)) throw new SnapshotSourceChangedException();
                return value;
            }, token).ConfigureAwait(false);
            if (result.Status == DocumentSnapshotSlot.ReadStatus.SourceChanged)
                throw new ArgumentException("文件内容或记录已变化，请重新检查。");
            return result.Status == DocumentSnapshotSlot.ReadStatus.Ready ? result.Value : null;
        }
        catch (SnapshotSourceChangedException)
        {
            slot.Abandon(handle.Owner, handle.Ticket, identity);
            throw new ArgumentException("文件内容或记录已变化，请重新检查。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            slot.Abandon(handle.Owner, handle.Ticket, identity);
            throw;
        }
    }
}
