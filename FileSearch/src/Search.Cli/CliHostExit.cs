using System.IO.Pipes;
using System.Text.Json;
using Search.Client;
using Search.Contracts;

namespace Search.Cli;

// Only the existing versioned exit transaction can close the Host. No quit RPC,
// process termination, forced cleanup or automatic continueExit is permitted here.
internal static class CliHostExit
{
    internal static CliCommand Parse(string[] args)
    {
        var data = CliCommand.DefaultDataDirectory; string? instance = null; var wait = 30;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 1; index < args.Length; index++)
        {
            var key = args[index];
            if (!seen.Add(key) || ++index >= args.Length) throw Invalid();
            var value = args[index];
            switch (key)
            {
                case "--data": data = LocalEndpoint.ValidateDataDirectory(value); break;
                case "--instance" when args[0] == "host-exit-status":
                    if (!Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty || id.ToString("D") != value) throw Invalid();
                    instance = value; break;
                case "--wait" when args[0] == "host-exit-if-idle":
                    if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                        out wait) || wait is < 1 or > 60) throw Invalid();
                    break;
                default: throw Invalid();
            }
        }
        if (args[0] == "host-exit-status" && instance is null) throw Invalid();
        return new(args[0], data, instance, null, null, wait, 0, ResultView.All);
    }

    internal static async Task<int> RunAsync(CliCommand command, CliPeerPin peer, Action<object> write,
        Action<object> notice, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(command.WaitSeconds));
        Guid? instance = null; ExitStatus? last = null; var commitAttempted = false;
        try
        {
            if (command.Verb == "host-exit-status")
            {
                instance = Guid.ParseExact(command.Id!, "D");
                last = await StatusAsync("observeExit", new { instanceId = instance.Value }, instance.Value, false).ConfigureAwait(false);
                write(new { kind = "host-exit-status", status = last.Value });
                return 0;
            }
            var inspected = await ExchangeAsync("inspectExit", new { }).ConfigureAwait(false);
            ExitSnapshot snapshot;
            try { snapshot = ExitProtocol.ReadSnapshotResponse(inspected.Envelope, inspected.Id); }
            catch (ArgumentException error) { throw new InvalidDataException("Host退出检查回复无法确认。", error); }
            instance = snapshot.InstanceId;
            write(new { kind = "host-exit-inspection", snapshot });
            if (snapshot.HasWork)
            {
                write(new { kind = "host-exit-refused-busy", message = "Host仍有工作，未提交退出，也未取消任何任务。" });
                return 4;
            }
            notice(new { kind = "host-exit-submission", snapshot,
                message = "仅提交无扫描/索引工作的已检查代次；Host将关闭新读取、撤销AI会话并等待在途输出。回应不明请保留instanceId核对，不强退进程。" });
            commitAttempted = true;
            last = await StatusAsync("commitExit", snapshot, snapshot.InstanceId, true).ConfigureAwait(false);
            while (true)
            {
                write(new { kind = "host-exit-status", status = last.Value });
                switch (last.Value.State)
                {
                    case ExitState.WorkChanged: return 4;
                    case ExitState.CleanupFailed: return 3;
                    case ExitState.WrongInstance:
                    case ExitState.StateUnknown: return 5;
                    case ExitState.Completed:
                        await peer.WaitForPinnedExitAsync(deadline.Token).ConfigureAwait(false);
                        write(new { kind = "host-exited", cleanupConfirmed = true, exitCode = peer.PinnedExitCode });
                        return peer.PinnedExitCode == 0 ? 0 : 3;
                }
                await Task.Delay(250, deadline.Token).ConfigureAwait(false);
                if (peer.PinnedProcessExited)
                {
                    write(new { kind = "host-process-exited", cleanupConfirmed = false, exitCode = peer.PinnedExitCode,
                        message = "进程已退出，但没有收到最终清理回执，不能据此报告清理成功。" });
                    return 5;
                }
                last = await StatusAsync("observeExit", new { instanceId = snapshot.InstanceId }, snapshot.InstanceId, false).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            write(new { kind = "host-exit-wait-expired", instanceId = instance, commitAttempted, lastStatus = last,
                message = "未强退Host；已提交的退出可能继续，使用原instanceId核对。" });
            return 4;
        }
        catch
        {
            if (commitAttempted) notice(new { kind = "host-exit-outcome-uncertain", instanceId = instance, lastStatus = last,
                message = "退出请求可能已生效。先核对原实例，不发送新的强制退出或清锁操作。" });
            throw;
        }

        async Task<ExitStatus> StatusAsync(string verb, object payload, Guid expected, bool allowWorkChanged)
        {
            var reply = await ExchangeAsync(verb, payload).ConfigureAwait(false);
            try { return ExitProtocol.ReadStatusResponse(reply.Envelope, reply.Id, expected, allowWorkChanged); }
            catch (ArgumentException error) { throw new InvalidDataException("Host退出状态回复无法确认。", error); }
        }
        async Task<(JsonElement Envelope, string Id)> ExchangeAsync(string verb, object payload)
        {
            await using var pipe = new NamedPipeClientStream(".", LocalEndpoint.Name(command.DataDirectory), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(3000, deadline.Token).ConfigureAwait(false);
            if (!peer.Verify(pipe)) throw new IOException("Host进程身份无法确认，未发送退出指令。");
            var id = Guid.NewGuid().ToString("N");
            await Frames.WriteAsync(pipe, new RpcRequest(verb, id, JsonSerializer.SerializeToElement(payload, Protocol.Json)), deadline.Token).ConfigureAwait(false);
            return (await Frames.ReadAsync<JsonElement>(pipe, deadline.Token).ConfigureAwait(false), id);
        }
    }
    private static ArgumentException Invalid() => new("Host退出参数无效；仅支持空闲代次退出或明确实例的只读状态核对。");
}
