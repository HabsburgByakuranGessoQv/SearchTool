using System.Threading.Channels;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    public ILinkedScanRunner? LinkedScans { get; init; }

    private async Task RunLinkedQueueAsync(Run run, ChannelWriter<BufferedItem<ResultItem>> results)
    {
        var source = LinkedScans ?? throw new NotSupportedException("链接授权生产者未配置。");
        var request = run.Info.Request;
        LinkedScanSelectionContract.RequireAvailable(request);
        var ordinaryOptions = new TextReadOptions(request.TextEncoding, request.TextLineEndings, request.ReadUnknownAsText,
            request.CompressedDocumentMode, DocumentReaderSelection.Copy(request.DocumentReaders));
        await source.RunAsync(run.Info.Id, request, () => WaitForResumeAsync(run), () => { _ = SignalStop(run); },
            async resource => await Publish(await ReadAsync(run, resource, selectedOptions: ordinaryOptions).ConfigureAwait(false)).ConfigureAwait(false),
            async session =>
            {
                if (await ReadLinkedAsync(run, session).ConfigureAwait(false) is { } item) await Publish(item).ConfigureAwait(false);
            }, run.Cancellation.Token).ConfigureAwait(false);
        DiscoveryFinished(run);

        async Task Publish(ResultItem item)
        {
            var lease = await run.Buffers.Results.AcquireAsync(BufferCharge.Result(item), run.SavingFailed.Token).ConfigureAwait(false);
            var transferred = false;
            lock (gate) { run.PassCandidates++; run.Discovered++; run.Outstanding++; }
            try { await results.WriteAsync(new(item, lease), run.SavingFailed.Token).ConfigureAwait(false); transferred = true; }
            finally
            {
                if (!transferred) { lease.Dispose(); lock (gate) run.Outstanding--; }
            }
        }
    }
}
