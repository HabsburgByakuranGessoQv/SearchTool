using System.Text.Json;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private readonly IWordListReader? wordLists;
    private async Task<JobInfo> PrepareStartAsync(ScanRequest request, string commandId, Preparation preparation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Reading a source must not hold the job gate or replace an existing task on failure.
        var copied = RequestSnapshot.CopyForSubmission(request);
        DeepDocumentSearch.RequireAvailable(copied);
        FilterReaderSelectionContract.RequireAvailable(copied);
        ConverterReaderSelectionContract.RequireAvailable(copied);
        ValidateResultScope(copied, cancellationToken);
        var wordReferences = WordListResolver.HasReferences(copied);
        var hashReferences = FileHashResolver.HasReferences(copied);
        var hasSources = wordReferences || hashReferences;
        if (!hasSources) return StartCore(copied, commandId, false, cancellationToken);
        var prepared = RequestSnapshot.PrepareTemplate(copied);
        EnsureExecution(prepared);
        if (wordReferences && wordLists is null) throw new InvalidOperationException("词表读取暂不可用。");
        EnsureHashReader(prepared);
        ScanRequest resolved;
        ThrowIfStartCancelled(commandId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // Release preparation limits before creating a task; a failed release must not leave an unacknowledged job.
        var preparationScope = execution?.EnterPreparation(ScanExecutionContract.Resolve(prepared.Execution));
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceHashes = new Dictionary<string, string>(StringComparer.Ordinal);
            var identities = new Dictionary<WordListFileIdentity, string>();
            resolved = wordReferences ? await WordListResolver.ResolveAsync(prepared, wordLists!, sourceHashes, identities, cancellationToken).ConfigureAwait(false) : prepared;
            if (hashReferences) resolved = await FileHashResolver.ResolveAsync(resolved, fileHasher!, wordLists, sourceHashes, identities, cancellationToken).ConfigureAwait(false);
            if (hasSources && JsonSerializer.SerializeToUtf8Bytes(resolved, Protocol.Json).Length > 256 * 1024)
                throw new ArgumentException("查找条件过多，请拆成较小的规则集。");
        }
        finally
        {
            await preparation.ObserveCallbacksAsync(preparation.CallbackTask()).ConfigureAwait(false);
            preparationScope?.Dispose();
        }
        cancellationToken.ThrowIfCancellationRequested();
        return StartCore(resolved, commandId, hasSources, cancellationToken);
    }
}
