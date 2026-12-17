using Search.Infrastructure.Reading.Filters;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    private readonly object filterConfigurationGate = new();
    private readonly FilterPolicyAuthority filterAuthority = new();
    private bool filterConfigurationClosing;
    private bool filterConfigurationApplying;

    // Saved state is review-only. Neither construction nor Read applies it.
    internal FilterConfigurationSnapshot ReadFilterConfiguration()
    {
        lock (filterConfigurationGate) return GetFilterConfigurationStore().Read();
    }
    internal long FilterConfigurationRevision => filterAuthority.Revision;

    // Future Host command must carry the exact reviewed settings and independent
    // approval. There is deliberately no public protocol/UI command yet.
    internal async Task<FilterConfigurationSnapshot> ApplyApprovedFilterConfigurationAsync(string? expectedStamp,
        long expectedRevision, bool enabled, FilterModuleApproval[] modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        var frozen = modules.ToArray();
        var approved = new FilterExecutionPolicy(enabled, frozen);
        FilterConfigurationStore store;
        lock (filterConfigurationGate)
        {
            store = GetFilterConfigurationStore();
            if (filterConfigurationApplying) throw new IOException("已有IFilter配置正在处理。");
            filterConfigurationApplying = true;
        }
        TrackedSourceLease? operation = null;
        try
        {
            // The Host cannot release its writer lifetime during publication.
            operation = RegisterTrackedSource();
            if (store.Read().Stamp != expectedStamp || filterAuthority.Revision != expectedRevision)
                throw new InvalidOperationException("IFilter设置已变化，未执行本次配置。");
            // Revoke first. Failure or uncertain publication must never keep a
            // superseded module running. Persisted data alone cannot re-enable it.
            var disabledRevision = filterAuthority.ReplaceApproved(expectedRevision, new(false, []));
            var saved = store.SaveApproved(expectedStamp, enabled, frozen);
            filterAuthority.ReplaceApproved(disabledRevision, approved);
            return saved;
        }
        finally
        {
            try { if (operation is not null) await operation.DisposeAsync().ConfigureAwait(false); }
            finally { lock (filterConfigurationGate) filterConfigurationApplying = false; }
        }
    }
    internal FrozenFilterSelection CaptureApprovedFilterSelection(string extension)
    {
        lock (filterConfigurationGate)
        {
            _ = GetFilterConfigurationStore(); // configured owner, not an arbitrary standalone reader
            return filterAuthority.Capture(extension);
        }
    }
    private FilterConfigurationStore GetFilterConfigurationStore()
    {
        if (filterConfigurationClosing || readerDataDirectory is null || readerWriterLock?.CanWrite != true)
            throw new IOException("IFilter配置会话未配置或正在关闭。");
        return new(readerDataDirectory);
    }
    private void CloseFilterConfiguration()
    {
        lock (filterConfigurationGate) filterConfigurationClosing = true;
        // Cancellation callbacks run outside configuration and reader-session locks.
        filterAuthority.Dispose();
    }
}
