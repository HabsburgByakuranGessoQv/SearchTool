using Search.Contracts;

namespace Search.Application;

/// <summary>Optional, host-owned cache for one recently navigated document.</summary>
public sealed class DocumentSnapshotCache : IDisposable
{
    private readonly JobCoordinator coordinator;
    private readonly Guid owner = Guid.NewGuid();
    private readonly DocumentSnapshotSlot slot;
    private readonly SemaphoreSlim gate = new(1, 1);
    private JobCoordinator.SnapshotNavigationHandle? current;
    private int disposed;

    public DocumentSnapshotCache(JobCoordinator coordinator)
    {
        this.coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        slot = new(owner, new DocumentSnapshotBudget(DocumentSnapshotSlot.MaximumAccountedBytes));
    }

    public async Task<HitNavigationResponse> NavigateHitsAsync(HitNavigationRequest request, CancellationToken token)
    {
        HitNavigationContract.Validate(request);
        token.ThrowIfCancellationRequested();
        if (request.CurrentRules) return await coordinator.NavigateHitsAsync(request, token).ConfigureAwait(false);
        if (Volatile.Read(ref disposed) != 0 || !gate.Wait(0))
            return await coordinator.NavigateHitsAsync(request, token).ConfigureAwait(false);
        try
        {
            var previous = current;
            if (current is { } existing && Matches(existing, request.JobId, request.ItemId, request.Sequence,
                    request.ExpectedSourceHash, request.ExpectedProvider) && existing.Identity.RuleId == request.RuleId)
            {
                try
                {
                    var response = await coordinator.NavigateSnapshotAsync(slot, existing, request, token).ConfigureAwait(false);
                    if (response is not null) return response;
                }
                catch (SnapshotRetiredException) { token.ThrowIfCancellationRequested(); }
                catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0) { }
                catch (ArgumentException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            try
            {
                var captured = await coordinator.CaptureSnapshotNavigationAsync(slot, owner, request, token).ConfigureAwait(false);
                if (captured is not null) { current = captured; return captured.FirstPage; }
            }
            catch (SnapshotRetiredException) { token.ThrowIfCancellationRequested(); }
            catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0) { }
            catch (ArgumentException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            current = previous is not null && slot.HasCurrent(owner, previous.Ticket, previous.Identity) ? previous : null;
        }
        finally { gate.Release(); }
        return await coordinator.NavigateHitsAsync(request, token).ConfigureAwait(false);
    }

    public async Task<PreviewFindResponse> FindInFileAsync(PreviewFindRequest request, CancellationToken token)
    {
        PreviewFindLayoutContract.Validate(request);
        token.ThrowIfCancellationRequested();
        if (request.CurrentSource) return await coordinator.FindInFileAsync(request, token).ConfigureAwait(false);
        if (Volatile.Read(ref disposed) != 0 || !gate.Wait(0))
            return await coordinator.FindInFileAsync(request, token).ConfigureAwait(false);
        try
        {
            if (current is { } existing && Matches(existing, request.JobId, request.ItemId, request.Sequence,
                    request.ExpectedSourceHash, request.ExpectedProvider))
            {
                try
                {
                    var response = await coordinator.FindInSnapshotAsync(slot, existing, request, token).ConfigureAwait(false);
                    if (response is not null) return response;
                }
                catch (SnapshotRetiredException) { token.ThrowIfCancellationRequested(); }
                catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0) { }
                catch (ArgumentException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        finally { gate.Release(); }
        return await coordinator.FindInFileAsync(request, token).ConfigureAwait(false);
    }

    public async Task<PreviewResponse> PreviewAsync(PreviewRequest request, CancellationToken token)
    {
        PreviewLayoutContract.Validate(request);
        token.ThrowIfCancellationRequested();
        if (request.CurrentSource || request.CurrentRules) return await coordinator.PreviewAsync(request, token).ConfigureAwait(false);
        if (Volatile.Read(ref disposed) != 0 || !gate.Wait(0))
            return await coordinator.PreviewAsync(request, token).ConfigureAwait(false);
        try
        {
            if (request.ExpectedLayoutHash is not null && request.Sequence is { } sequence && current is { } existing &&
                Matches(existing, request.JobId, request.ItemId, sequence, request.ExpectedSourceHash, request.ExpectedProvider) &&
                (request.FindLayout || request.LayoutRuleId == existing.Identity.RuleId))
            {
                try
                {
                    var response = await coordinator.PreviewSnapshotAsync(slot, existing, request, token).ConfigureAwait(false);
                    if (response is not null) return response;
                }
                catch (SnapshotRetiredException) { token.ThrowIfCancellationRequested(); }
                catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0) { }
                catch (ArgumentException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        finally { gate.Release(); }
        return await coordinator.PreviewAsync(request, token).ConfigureAwait(false);
    }

    private static bool Matches(JobCoordinator.SnapshotNavigationHandle handle, string jobId, string itemId, long sequence,
        string? sourceHash, string? provider) =>
        handle.Identity.JobId == jobId && handle.Identity.ItemId == itemId && handle.Identity.Sequence == sequence &&
        (sourceHash is null || string.Equals(sourceHash, handle.Identity.SourceHash, StringComparison.OrdinalIgnoreCase) &&
            provider == handle.Identity.Provider);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) slot.Dispose();
    }
}
