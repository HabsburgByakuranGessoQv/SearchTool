using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public async Task<BodyIndexStatus> ReadBodyIndexStateAsync(CancellationToken token = default)
    {
        var state = await CallAsync<BodyIndexStatus>("bodyIndexState", new { }, token).ConfigureAwait(false);
        ValidateIndexReply(() => BodyIndexProtocol.Validate(state));
        return state;
    }
    public Task<BodyIndexOperationView> BuildBodyIndexAsync(BodyIndexBuildCommand command, CancellationToken token = default)
    {
        command = BodyIndexControlContract.Copy(command);
        return IndexOperationAsync("bodyIndexBuild", command, command.CommandId, command.Definition.Id, command.Kind, token);
    }
    public Task<BodyIndexOperationView> RefreshBodyIndexesAsync(string commandId, CancellationToken token = default) =>
        IndexOperationAsync("bodyIndexRefresh", new BodyIndexCommandKey(IndexId(commandId)), commandId, null, BodyIndexOperationKind.Refresh, token);
    public Task<BodyIndexOperationView> SelectBodyIndexAsync(string commandId, string indexId, CancellationToken token = default) =>
        IndexOperationAsync("bodyIndexSelect", new BodyIndexTargetCommand(IndexId(commandId), IndexId(indexId)), commandId, indexId,
            BodyIndexOperationKind.Select, token);
    public Task<BodyIndexOperationView> SelectBodyIndexesAsync(BodyIndexSelectionCommand command, CancellationToken token = default)
    {
        command = BodyIndexSelectionContract.Copy(command);
        return IndexOperationAsync("bodyIndexSelectMany", command, command.CommandId, null, BodyIndexOperationKind.SelectMany, token);
    }
    public Task<BodyIndexOperationView> ReconcileBodyIndexAsync(string commandId, string indexId, CancellationToken token = default) =>
        IndexOperationAsync("bodyIndexReconcile", new BodyIndexTargetCommand(IndexId(commandId), IndexId(indexId)), commandId, indexId,
            BodyIndexOperationKind.Reconcile, token);
    public async Task<BodyIndexOperationView> CancelBodyIndexAsync(string commandId, CancellationToken token = default)
    {
        var value = await CallAsync<BodyIndexOperationView>("bodyIndexCancel", new BodyIndexCommandKey(IndexId(commandId)), token).ConfigureAwait(false);
        ValidateIndexReply(() => BodyIndexProtocol.Validate(value));
        if (value.CommandId != commandId) throw InvalidIndexReply();
        return value;
    }
    public async Task<BodyIndexCommandLookup> ReadBodyIndexCommandAsync(string commandId, CancellationToken token = default)
    {
        var lookup = await CallAsync<BodyIndexCommandLookup>("bodyIndexCommand", new BodyIndexCommandKey(IndexId(commandId)), token).ConfigureAwait(false);
        if (lookup.CommandId != commandId) throw InvalidIndexReply();
        if (lookup.Operation is { } operation)
        {
            ValidateIndexReply(() => BodyIndexProtocol.Validate(operation));
            if (operation.CommandId != commandId) throw InvalidIndexReply();
        }
        return lookup;
    }
    public async Task<BodyIndexBuildReceipt> ReadBodyIndexBuildReceiptAsync(BodyIndexBuildCommand command, CancellationToken token = default)
    {
        command = BodyIndexControlContract.Copy(command);
        var receipt = await CallAsync<BodyIndexBuildReceipt>("bodyIndexBuildReceipt", command, token).ConfigureAwait(false);
        if (receipt.CommandId != command.CommandId || receipt.IndexId != command.Definition.Id || !Enum.IsDefined(receipt.State))
            throw InvalidIndexReply();
        return receipt;
    }
    public async Task<BodyIndexDefinition> ReadBodyIndexDefinitionAsync(string indexId, CancellationToken token = default)
    {
        var definition = await CallAsync<BodyIndexDefinition>("bodyIndexDefinition", new BodyIndexTarget(IndexId(indexId)), token).ConfigureAwait(false);
        BodyIndexDefinition? copy = null;
        ValidateIndexReply(() => copy = BodyIndexDefinitionContract.Copy(definition));
        if (copy!.Id != indexId) throw InvalidIndexReply();
        return copy!;
    }
    public async Task<BodyIndexStatus> DisableBodyIndexAsync(CancellationToken token = default)
    {
        var state = await CallAsync<BodyIndexStatus>("bodyIndexDisable", new { }, token).ConfigureAwait(false);
        ValidateIndexReply(() => BodyIndexProtocol.Validate(state));
        if (state.Enabled || state.SelectedIndexId is not null) throw InvalidIndexReply();
        return state;
    }
    private async Task<BodyIndexOperationView> IndexOperationAsync(string operation, object request, string commandId,
        string? indexId, BodyIndexOperationKind kind, CancellationToken token)
    {
        var value = await CallAsync<BodyIndexOperationView>(operation, request, token).ConfigureAwait(false);
        ValidateIndexReply(() => BodyIndexProtocol.Validate(value));
        if (value.CommandId != commandId || value.IndexId != indexId || value.Kind != kind) throw InvalidIndexReply();
        return value;
    }
    private static string IndexId(string value) => BodyIndexDefinitionContract.Id(value) ? value :
        throw new ArgumentException("索引或操作标识无效。");
    private static void ValidateIndexReply(Action validate)
    {
        try { validate(); } catch (ArgumentException error) { throw new InvalidDataException("返回的索引状态无法确认。", error); }
    }
    private static InvalidDataException InvalidIndexReply() => new("返回的索引状态与本次操作不一致。");
}

