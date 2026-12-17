using Search.Contracts;
using Search.Infrastructure.Reading.Converters;

namespace Search.Infrastructure.Reading;

public sealed partial class LocalContentReader
{
    private readonly object converterConfigurationGate = new();
    private readonly ConverterPolicyAuthority converterAuthority = new();
    private bool converterConfigurationClosing, converterConfigurationApplying;

    // Review-only state, not loaded at startup and never used to restore authority.
    public ExternalConverterState ReadConverterConfigurationState()
    {
        lock (converterConfigurationGate)
        {
            var saved = GetConverterConfigurationStore().Read();
            return new(ExternalConverterContract.Available, converterAuthority.Enabled, converterAuthority.Revision,
                saved.Stamp, saved.Enabled, ExternalConverterReviewContract.CopyPlans(saved.Modules),
                "保存计划不是执行批准。外部转换器执行仍关闭，硬磁盘配额及完整搜索重开未闭合。");
        }
    }

    // A future RPC/UI must explicitly review this complete decision. No plugin
    // discovery, imported XML, saved flag or caller digest constitutes consent.
    public async Task<ExternalConverterState> ApplyReviewedConverterConfigurationAsync(ExternalConverterReview review, CancellationToken token)
    {
        var frozen = ExternalConverterReviewContract.Freeze(review);
        if (frozen.Enable && !ExternalConverterContract.Available)
            throw new NotSupportedException("外部转换器执行尚未开放，未保存启用决定。");
        token.ThrowIfCancellationRequested();
        ConverterConfigurationStore store;
        lock (converterConfigurationGate)
        {
            store = GetConverterConfigurationStore();
            if (converterConfigurationApplying) throw new IOException("已有转换器配置正在处理。");
            converterConfigurationApplying = true;
        }
        TrackedSourceLease? operation = null;
        try
        {
            // Protect the Host writer lock until every publication/verification step
            // ends. Stop observing cancellation once the state-changing sequence starts.
            operation = RegisterTrackedSource();
            token.ThrowIfCancellationRequested();
            if (store.Read().Stamp != frozen.ExpectedStamp || converterAuthority.Revision != frozen.ExpectedRevision)
                throw new InvalidOperationException("转换器配置或批准已变化，未执行本次复核。");
            var disabled = converterAuthority.ReplaceApproved(frozen.ExpectedRevision, false, []);
            store.SaveReviewed(frozen.ExpectedStamp, frozen.Enable, frozen.Plans);
            // A close racing publication keeps the authority closed. Failure leaves
            // the saved intent available for review but cannot resurrect execution.
            converterAuthority.ReplaceApproved(disabled, frozen.Enable, frozen.Plans);
            return ReadConverterConfigurationState();
        }
        finally
        {
            try { if (operation is not null) await operation.DisposeAsync().ConfigureAwait(false); }
            finally { lock (converterConfigurationGate) converterConfigurationApplying = false; }
        }
    }

    internal ConverterPolicyAuthority.Admission AdmitConverter(FrozenConverterSelection selection, ExternalConverterPlan requested)
    {
        lock (converterConfigurationGate)
        {
            _ = GetConverterConfigurationStore();
            if (!ExternalConverterContract.Available) throw new NotSupportedException("外部转换器执行尚未开放。");
            return converterAuthority.Begin(selection, requested);
        }
    }

    private ConverterConfigurationStore GetConverterConfigurationStore()
    {
        if (converterConfigurationClosing || readerDataDirectory is null || readerWriterLock?.CanWrite != true)
            throw new IOException("转换器配置会话未配置或正在关闭。");
        return new(readerDataDirectory);
    }
    private void CloseConverterConfiguration()
    {
        lock (converterConfigurationGate) converterConfigurationClosing = true;
        converterAuthority.Dispose(); // callbacks outside configuration/reader locks
    }
    private void CloseReadingConfigurations()
    {
        List<Exception>? errors = null;
        try { CloseFilterConfiguration(); } catch (Exception error) { (errors ??= []).Add(error); }
        try { CloseConverterConfiguration(); } catch (Exception error) { (errors ??= []).Add(error); }
        if (errors is not null) throw new IOException("读取配置均已开始关闭，但部分撤销通知失败，不能声称退出完成。", new AggregateException(errors));
    }
}
