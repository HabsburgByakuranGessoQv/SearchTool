using Search.Contracts;

namespace Search.CoreHost;

internal static class LinkedStartCancellation
{
    internal static StartReceipt Cancel(string commandId, Func<string, StartReceipt> cancel,
        Func<string, bool> revokePending)
    {
        // A failed cancellation must not silently consume a still-usable approval.
        var receipt = cancel(commandId);
        return Observe(commandId, receipt, revokePending);
    }

    internal static StartReceipt Observe(string commandId, StartReceipt receipt, Func<string, bool> revokePending)
    {
        StartControlContract.Validate(receipt, commandId);
        // An in-flight cancellation can still fail, so retain approval until a terminal receipt.
        if (receipt.State is StartReceiptState.Cancelled or StartReceiptState.Accepted)
            revokePending(commandId);
        return receipt;
    }
}
