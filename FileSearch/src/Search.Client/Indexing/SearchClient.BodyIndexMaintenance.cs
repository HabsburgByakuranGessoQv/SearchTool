using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public Task<BodyIndexOperationView> RenewBodyIndexAsync(BodyIndexRenewalCommand command, CancellationToken token = default)
    {
        command = BodyIndexRenewalContract.Copy(command);
        return IndexOperationAsync("bodyIndexRenew", command, command.CommandId, command.IndexId, BodyIndexOperationKind.Renew, token);
    }
    public async Task<BodyIndexBuildReceipt> ReadBodyIndexRenewalReceiptAsync(BodyIndexRenewalCommand command, CancellationToken token = default)
    {
        command = BodyIndexRenewalContract.Copy(command);
        var receipt = await CallAsync<BodyIndexBuildReceipt>("bodyIndexRenewalReceipt", command, token).ConfigureAwait(false);
        if (receipt.CommandId != command.CommandId || receipt.IndexId != command.IndexId || !Enum.IsDefined(receipt.State))
            throw InvalidIndexReply();
        return receipt;
    }
}

