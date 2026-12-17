using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Search.Application;
using Search.Contracts;

namespace Search.CoreHost;

// Host output lease protocol. Production has no grant-creation path yet.
internal static class McpLeaseRpcSession
{
    internal static async Task RunAsync(NamedPipeServerStream pipe, RpcRequest begin, McpSessionRegistry registry,
        SemaphoreSlim slots, CancellationToken stopping)
    {
        if (begin.Command != "mcpBeginDelivery" || begin.ProtocolVersion != Protocol.Version ||
            string.IsNullOrWhiteSpace(begin.RequestId) || begin.RequestId.Length > 128)
            throw new InvalidDataException("Invalid lease request.");
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid == 0)
            throw new IOException("Lease peer PID unavailable.");
        using var peer = Process.GetProcessById(checked((int)pid));
        var handle = peer.SafeHandle;
        if (handle.IsInvalid || handle.IsClosed || WaitForSingleObject(handle, 0) != 258 ||
            !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var confirmed) || confirmed != pid)
            throw new IOException("Lease peer identity unconfirmed.");
        var request = begin.Payload.Deserialize<McpRevisionRequest>(Protocol.Json) ?? throw new InvalidDataException("Invalid lease request.");
        if (!slots.Wait(0)) throw new InvalidOperationException("Lease capacity reached.");
        var admitted = false; var completed = false;
        try
        {
            var lease = registry.BeginDelivery(request.ConnectionId, request.Revision, request.ScopeId);
            admitted = true;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            await Frames.WriteAsync(pipe, new RpcResponse(begin.RequestId, true, JsonSerializer.SerializeToElement(true)), deadline.Token).ConfigureAwait(false);
            var finish = await Frames.ReadAsync<RpcRequest>(pipe, deadline.Token).ConfigureAwait(false);
            if (finish.Command is not ("mcpFinishDelivery" or "mcpCancelDelivery") || finish.RequestId != begin.RequestId || finish.ProtocolVersion != Protocol.Version ||
                finish.Payload.ValueKind != JsonValueKind.Object || finish.Payload.EnumerateObject().Any() ||
                WaitForSingleObject(handle, 0) != 258 || !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var finishPid) || finishPid != pid)
                throw new InvalidDataException("Lease completion is unconfirmed.");
            await AcknowledgeCompletionAsync(lease, () => Frames.WriteAsync(pipe,
                new RpcResponse(begin.RequestId, true, JsonSerializer.SerializeToElement(true)), deadline.Token),
                () => completed = true).ConfigureAwait(false);
        }
        catch (Exception error) when (admitted && error is not OutOfMemoryException)
        {
            // A missing completion never releases an admitted lease. An ack write failure
            // does not undo the already observed matching output completion.
        }
        finally { if (!admitted || completed) slots.Release(); }
    }

    internal static async Task AcknowledgeCompletionAsync(McpDeliveryLease lease, Func<Task> writeReply, Action completionRecorded)
    {
        // Only called after validating the matching finish/cancel. Keep the drain
        // pending until the final frame write settles; ordinary Host exit otherwise
        // cancels the listener token before that acknowledgement can be delivered.
        try { await writeReply().ConfigureAwait(false); }
        finally { lease.ConfirmFinished(); completionRecorded(); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
