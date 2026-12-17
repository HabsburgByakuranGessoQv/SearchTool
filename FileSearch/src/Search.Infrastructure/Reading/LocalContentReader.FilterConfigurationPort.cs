using Search.Contracts;
using Search.Infrastructure.Reading.Filters;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    public FilterModuleConfiguration? ObserveFilterConfiguration(string extension, CancellationToken token)
    {
        lock (filterConfigurationGate) _ = GetFilterConfigurationStore();
        token.ThrowIfCancellationRequested();
        var observed = FilterRegistrationReader.Read(extension);
        token.ThrowIfCancellationRequested();
        if (observed is null) return null;
        var module = new FilterModuleApproval(observed.Extension, observed.ModulePath, observed.ModuleSha256,
            observed.FilterClass, observed.Architecture.ToString());
        // Observe only the initial executable scope; no registration can grant approval.
        _ = new FilterExecutionPolicy(false, [module]);
        return ToPublic(module);
    }
    public FilterConfigurationState ReadFilterConfigurationState()
    {
        lock (filterConfigurationGate)
        {
            var saved = GetFilterConfigurationStore().Read();
            var state = new FilterConfigurationState(FilterConfigurationContract.Available, filterAuthority.Enabled,
                filterAuthority.Revision, saved.Stamp, saved.Enabled, saved.Modules.Select(ToPublic).ToArray(),
                "保存配置仅供复核，不会自动启用；必须明确批准当前模块。完整扫描和重开入口未闭合，执行仍关闭。");
            FilterConfigurationContract.Validate(state); return state;
        }
    }
    public async Task<FilterConfigurationState> ApplyReviewedFilterConfigurationAsync(FilterConfigurationChange change, CancellationToken token)
    {
        var frozen = FilterConfigurationContract.Freeze(change);
        FilterConfigurationContract.RequireAvailable(frozen.Enabled);
        token.ThrowIfCancellationRequested();
        await ApplyApprovedFilterConfigurationAsync(frozen.ExpectedStamp, frozen.ExpectedRevision, frozen.Enabled,
            frozen.Modules.Select(value => new FilterModuleApproval(value.Extension, value.ModulePath,
                value.ModuleSha256, value.FilterClass, value.Architecture)).ToArray()).ConfigureAwait(false);
        // Do not claim cancellation means the persisted write did not happen.
        return ReadFilterConfigurationState();
    }
    private static FilterModuleConfiguration ToPublic(FilterModuleApproval module) =>
        new(module.Extension, module.ModulePath, module.ModuleSha256, module.FilterClass, module.Architecture);
}
