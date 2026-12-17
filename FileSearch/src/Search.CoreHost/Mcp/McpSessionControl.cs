using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Search.Contracts;

namespace Search.CoreHost;

// Internal control-channel building block. It is not routed by the production
// listener until desktop approval and every MCP request are bound to this session.
internal static class McpSessionControl
{
    internal static async Task RunAsync(NamedPipeServerStream pipe, RpcRequest request,
        McpSessionCredentials credentials, CancellationToken stopping, TimeSpan? pendingTimeout = null)
    {
        var wait = pendingTimeout ?? TimeSpan.FromMinutes(5);
        if (wait <= TimeSpan.Zero || wait > TimeSpan.FromMinutes(5)) throw new ArgumentOutOfRangeException(nameof(pendingTimeout));
        if (request.Command != "mcpOpenSession" || request.ProtocolVersion != Protocol.Version ||
            string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > 128)
            throw new InvalidDataException("AI 连接请求无效。");
        if (request.Payload.ValueKind != JsonValueKind.Object) throw new InvalidDataException("AI 连接请求无效。");
        string? connectionId = null;
        foreach (var property in request.Payload.EnumerateObject())
        {
            if (connectionId is not null || property.Name != "connectionId" || property.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("AI 连接请求无效。");
            connectionId = property.Value.GetString();
            if (!McpIdentity.IsValid(connectionId)) throw new InvalidDataException("AI 连接请求无效。");
        }
        if (connectionId is null) throw new InvalidDataException("AI 连接请求无效。");
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid == 0)
            throw new IOException("无法确认 AI 连接。");
        using var peer = Process.GetProcessById(checked((int)pid));
        var handle = peer.SafeHandle;
        if (handle.IsInvalid || handle.IsClosed || WaitForSingleObject(handle, 0) != 258 ||
            !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var verified) || verified != pid)
            throw new IOException("无法确认 AI 连接。");

        var pending = credentials.CreatePending(connectionId);
        using var monitorStop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        Task? monitor = null, peerExit = null;
        try
        {
            // Fixed binary record avoids putting the secret in a JsonElement or
            // an ordinary frame buffer that cannot be cleared by this owner.
            var record = new byte[49];
            try
            {
                record[0] = 1;
                if (!pending.SessionId.TryWriteBytes(record.AsSpan(1, 16))) throw new IOException("AI 连接无法建立。");
                pending.Secret.CopyTo(record, 17);
                await WriteWithDeadlineAsync(pipe, record, stopping).ConfigureAwait(false);
            }
            finally { CryptographicOperations.ZeroMemory(record); }
            CryptographicOperations.ZeroMemory(pending.Secret);
            monitor = MonitorAsync(pipe, monitorStop.Token);
            peerExit = peer.WaitForExitAsync(monitorStop.Token);
            var approval = credentials.WaitForApprovalAsync(pending.SessionId);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            var deadline = Task.Delay(wait, timeout.Token);
            var first = await Task.WhenAny(approval, monitor, peerExit, deadline).ConfigureAwait(false);
            if (first != approval || !await approval.ConfigureAwait(false) || !credentials.IsApproved(pending.SessionId) || monitor.IsCompleted ||
                peerExit.IsCompleted || WaitForSingleObject(handle, 0) != 258 ||
                !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var current) || current != pid)
                return;
            timeout.Cancel();
            await WriteWithDeadlineAsync(pipe, new byte[] { 1 }, stopping).ConfigureAwait(false);
            var revoked = credentials.WaitForRevocationAsync(pending.SessionId);
            var end = await Task.WhenAny(monitor, peerExit, revoked).ConfigureAwait(false);
            await end.ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pending.Secret);
            try
            {
                try { monitorStop.Cancel(); }
                finally { pipe.Dispose(); }
                if (monitor is not null)
                    try { await monitor.ConfigureAwait(false); } catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
                if (peerExit is not null)
                    try { await peerExit.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
            finally
            {
                // Do not claim the session retired while an admitted output or source is unresolved.
                await credentials.RetireAndDrainAsync(pending.SessionId).ConfigureAwait(false);
            }
        }
    }

    private static async Task MonitorAsync(Stream pipe, CancellationToken token)
    {
        var one = new byte[1];
        if (await pipe.ReadAsync(one, token).ConfigureAwait(false) != 0)
            throw new InvalidDataException("AI 控制连接包含意外数据。");
    }

    private static async Task WriteWithDeadlineAsync(Stream pipe, ReadOnlyMemory<byte> bytes, CancellationToken stopping)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await pipe.WriteAsync(bytes, deadline.Token).ConfigureAwait(false);
        await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
