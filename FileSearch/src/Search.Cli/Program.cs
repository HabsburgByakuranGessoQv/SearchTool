using System.Text;
using System.Text.Json;
using Search.Client;
using Search.Contracts;

namespace Search.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        CliCommand? command = null; string? jobId = null; var submitting = false;
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            command = CliCommand.Parse(args);
            if (command.Verb == "help") { Console.WriteLine(Help); return 0; }
            if (command.DataDirectory.Length == 0)
                throw new ArgumentException("请用 --data 指定同一便携软件实例的数据目录。");
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("CLI目前仅支持Windows本机。");
            var expectedHost = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "core", "Search.CoreHost.exe"));
            using var peer = new CliPeerPin(expectedHost);
            var client = new SearchClient(command.DataDirectory);
            client.SetPeerVerifier(peer.Verify);
            if (command.StartHost)
                await CliHostStartup.EnsureAsync(client, peer, expectedHost, command.DataDirectory, WriteError, stop.Token).ConfigureAwait(false);
            if (command.Verb is "host-exit-if-idle" or "host-exit-status")
                return await CliHostExit.RunAsync(command, peer, Write, WriteError, stop.Token).ConfigureAwait(false);
            switch (command.Verb)
            {
                case "search":
                    if (command.InputFile is { } conditionsFile)
                    {
                        var bytes = await CliLocalInput.ReadAsync(conditionsFile, SavedScanConditionsContract.MaximumBytes, stop.Token).ConfigureAwait(false);
                        var desktop = CliDesktopConditions.Unwrap(bytes);
                        command = command with { Request = await client.DecodeScanConditionsAsync(desktop.Conditions, stop.Token).ConfigureAwait(false) };
                        if (desktop.DesktopLocations)
                            WriteError(new { kind = "notice", message = "本次使用保存时的具体位置；如需按当前环境展开位置，请在桌面中打开条件。" });
                    }
                    // Print the durable key BEFORE submitting. An interrupted reply is
                    // not permission to generate a second job or cancel a user's job.
                    WriteError(new { kind = "submission", commandId = command.CommandId });
                    submitting = true;
                    var job = await client.StartAsync(command.Request!, command.CommandId!, stop.Token).ConfigureAwait(false);
                    jobId = job.Id;
                    ValidateJob(job, jobId);
                    if (job.CommandId != command.CommandId ||
                        !CliRequestIntent.Same(command.Request!, job.Request))
                        throw new InvalidDataException("回执与本次条件不一致；操作标识可能已用于其他条件。请用receipt核对，不要自动重复提交。");
                    submitting = false;
                    Write(new { kind = "accepted", commandId = command.CommandId, job });
                    if (command.WaitSeconds == 0) return 0;
                    using (var wait = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                    {
                        wait.CancelAfter(TimeSpan.FromSeconds(command.WaitSeconds));
                        try
                        {
                            while (job.Status is JobStatus.Queued or JobStatus.Running or JobStatus.Pausing or JobStatus.Paused or JobStatus.Stopping)
                            {
                                await Task.Delay(1000, wait.Token).ConfigureAwait(false);
                                job = await client.GetJobAsync(jobId!, wait.Token).ConfigureAwait(false);
                                ValidateJob(job, jobId!);
                            }
                            Write(new { kind = "finished", job });
                            return job.Status == JobStatus.Completed ? 0 : 3;
                        }
                        catch (OperationCanceledException) when (!stop.IsCancellationRequested && wait.IsCancellationRequested)
                        {
                            Write(new { kind = "wait-expired", jobId, continuesInHost = true });
                            return 4;
                        }
                    }
                case "status":
                    var status = await client.GetJobAsync(command.Id!, stop.Token).ConfigureAwait(false);
                    ValidateJob(status, command.Id!); Write(new { kind = "status", job = status }); return 0;
                case "pause":
                case "resume":
                case "stop":
                    jobId = command.Id; submitting = true;
                    WriteError(new { kind = "job-control-submission", action = command.Verb, jobId });
                    var controlled = await client.CallAsync<JobInfo>(command.Verb, new JobCommand(jobId!), stop.Token).ConfigureAwait(false);
                    ValidateJob(controlled, jobId!); submitting = false;
                    Write(new { kind = "job-control-reply", action = command.Verb, job = controlled }); return 0;
                case "receipt": Write(new { kind = "receipt", receipt = await client.GetStartReceiptAsync(command.Id!, stop.Token).ConfigureAwait(false) }); return 0;
                case "indexes": Write(new { kind = "indexes", state = await client.ReadBodyIndexStateAsync(stop.Token).ConfigureAwait(false) }); return 0;
                case "index-definition":
                    Write(new { kind = "index-definition", definition = await client.ReadBodyIndexDefinitionAsync(command.Id!, stop.Token).ConfigureAwait(false) }); return 0;
                case "index-operation":
                    Write(new { kind = "index-operation", lookup = await client.ReadBodyIndexCommandAsync(command.Id!, stop.Token).ConfigureAwait(false) }); return 0;
                case "index-cancel":
                    command = command with { CommandId = command.Id }; submitting = true;
                    WriteError(new { kind = "index-cancel-submission", commandId = command.CommandId });
                    var cancelled = await client.CancelBodyIndexAsync(command.Id!, stop.Token).ConfigureAwait(false);
                    submitting = false; Write(new { kind = "index-cancel-requested", operation = cancelled }); return 0;
                case "index-build":
                case "index-receipt":
                    var build = await CliIndexCommands.ReadAsync(command.InputFile!, stop.Token).ConfigureAwait(false);
                    command = command with { CommandId = build.CommandId, Id = build.Definition.Id };
                    if (command.Verb == "index-receipt")
                    {
                        Write(new { kind = "index-receipt", receipt = await client.ReadBodyIndexBuildReceiptAsync(build, stop.Token).ConfigureAwait(false) }); return 0;
                    }
                    // Preserve the exact request file for durable receipt recovery.
                    WriteError(new { kind = "index-submission", command = build }); submitting = true;
                    var operation = await client.BuildBodyIndexAsync(build, stop.Token).ConfigureAwait(false);
                    submitting = false; Write(new { kind = "index-accepted", operation });
                    return await CliIndexCommands.WaitAsync(client, operation, command.WaitSeconds, Write, stop.Token).ConfigureAwait(false);
                case "results": return await ResultsAsync(client, command, stop.Token).ConfigureAwait(false);
                case "hits":
                    var navigation = CliHitReport.Decode(await CliLocalInput.ReadAsync(command.InputFile!, CliHitReport.MaximumRequestBytes, stop.Token).ConfigureAwait(false));
                    return await CliHitReport.RunAsync(navigation, command.Limit, client.NavigateHitsAsync, Write, stop.Token).ConfigureAwait(false);
                case "examples": return await CliRuleExamples.RunAsync(client, command, Write, stop.Token).ConfigureAwait(false);
                case "example-suite": return await CliRuleExampleSuite.RunAsync(client, command, Write, stop.Token).ConfigureAwait(false);
                default: throw new InvalidOperationException("不支持的命令。");
            }
        }
        catch (OperationCanceledException)
        {
            WriteError(new { kind = "cancelled", commandId = command?.CommandId, jobId, submissionMayHaveCompleted = submitting,
                message = "仅停止本次CLI等待，不追加取消动作；已发送操作可能继续或已生效。搜索用receipt、任务控制用status、索引用index-operation或原请求index-receipt核对，不要重新生成操作标识。" });
            return 130;
        }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or InvalidOperationException or TimeoutException or
            UnauthorizedAccessException or PlatformNotSupportedException or SearchServiceException or JsonException or System.ComponentModel.Win32Exception)
        {
            WriteError(new { kind = "error", commandId = command?.CommandId, jobId, submissionMayHaveCompleted = submitting,
                message = error.Message, guidance = "请使用同包Host。搜索提交不明用receipt核对；任务控制用status核对；索引用index-operation或原请求index-receipt核对，不要重复提交新标识。" });
            return error is ArgumentException or JsonException ? 2 : 5;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static async Task<int> ResultsAsync(SearchClient client, CliCommand command, CancellationToken token)
    {
        long? boundary = null; long? total = null; string? cursor = null; var count = 0;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var writer = new CliResultWriter(Console.Out, command.Format);
        do
        {
            var page = await client.QueryAsync(new(command.Id!, Boundary: boundary, Cursor: cursor,
                PageSize: Math.Min(100, command.Limit - count), View: command.View), token).ConfigureAwait(false);
            if (boundary is { } fixedBoundary && page.Boundary != fixedBoundary ||
                total is { } fixedTotal && page.Total != fixedTotal || page.Total < 0 ||
                page.Items.Length > Math.Min(100, command.Limit - count) ||
                page.Items.Length == 0 && page.NextCursor is not null)
                throw new InvalidDataException("结果快照边界或分页无法确认。");
            boundary ??= page.Boundary;
            total ??= page.Total;
            if (count == 0) writer.Begin(command.Id!, boundary.Value, command.View, page.Total);
            foreach (var item in page.Items) { token.ThrowIfCancellationRequested(); writer.Item(item); count++; }
            cursor = page.NextCursor;
            if (cursor is not null && (cursor.Length > 8192 || !cursors.Add(cursor))) throw new InvalidDataException("结果游标重复或过长，未继续读取。");
        } while (cursor is not null && count < command.Limit);
        writer.End(cursor is not null);
        return cursor is null ? 0 : 4;
    }
    private static void Write(object value) => Console.Out.WriteLine(JsonSerializer.Serialize(value, Protocol.Json));
    private static void ValidateJob(JobInfo job, string expectedId)
    {
        if (job is null || string.IsNullOrWhiteSpace(job.Id) || job.Id.Length > 256 || job.Id != expectedId ||
            !Enum.IsDefined(job.Status) || job.Request is null || job.Discovered < 0 || job.Processed < 0 || job.LastSequence < 0)
            throw new InvalidDataException("任务回复身份或状态无法确认。");
    }
    private static void WriteError(object value) => Console.Error.WriteLine(JsonSerializer.Serialize(value, Protocol.Json));

    private const string Help = """
        Search.Cli：默认连接已打开的同包Host；只有--start-host才请求启动，不强退服务。
        search --root 本机位置 [--root 其他位置] [--text 普通文字] [--match-case]
               [--no-subfolders] [--command-id 操作标识] [--wait 1至3600秒]
        search --conditions 保存条件文件 [--command-id 操作标识] [--wait 1至3600秒]
        保存条件由原Host验证，不能与--root/--text等临时条件混用，不直接执行SRF脚本。
        status 任务标识
        pause 任务标识
        resume 任务标识
        stop 任务标识
        以上控制只作用于明确任务，返回其当前状态；Stopping不等于已经停止，不强制结束Host。
        receipt 操作标识
        results 任务标识 [--view all|found|issues|undetermined] [--limit 1至100000]
                [--format jsonl|csv|tsv|html]
        hits --request 历史观察JSON [--limit 1至10000]
        观察JSON须含jobId/itemId/sequence/sourceHash/provider/ruleId/layoutHash，后两项可为null。
        仅导出确认与原扫描布局相同的命中和前后文，不重算当前规则；部分读取仍明确标记。
        examples --rule 已保存规则标识 --request 正反例集合.json
        仅按已保存规则解释核对最多64样本，不写规则/任务/样本结论；解释身份变化即拒绝。
        含未保存LIKE覆盖的样本须先在桌面处理，不在CLI猜测选项。全部明确符合才返回0，否则3。
        examples --suite 集合清单.json
        清单版本1含entries数组，每项ruleId/examplesFile；可相对清单位置引用，必须本机文件。
        全部加载并核对同一规则快照后才运行，最多256文件/2048样本/16MiB，集合总预算300秒。
        indexes
        index-definition 索引标识
        index-build --request 本机构建JSON [--wait 1至3600秒]
        index-receipt --request 原构建JSON
        index-operation 操作标识
        index-cancel 操作标识
        host-exit-if-idle [--wait 1至60秒]
        host-exit-status --instance 检查时返回的实例UUID
        空闲退出先检查扫描/索引工作与代次，状态变化即拒绝；提交后关闭新读取、撤销AI会话并等待输出。
        不取消活动扫描/索引，不强退，不自动重试清理；未确认的在途输出可能持续等待。
        构建JSON须含commandId/kind/definition/expectedGenerationId/selectOnComplete；
        kind为Create/Update/Rebuild，后两项须给明确旧代次。不会自动选择刚建索引，除非JSON明确要求。
        索引操作不明时保留原JSON先核对回执。index-cancel只请求取消指定操作，不是删除索引。
        所有命令可加 --data 本机数据目录；默认当前用户FileSearch目录。
        search和index-build可显式加--start-host：未发现已验证Host时请求启动同包Host，最多等60秒。
        不强退、清锁、替换已绑定进程或授予桌面MCP权限。后台Host不随CLI退出，可用同包桌面或host-exit-if-idle正常退出。
        stdout默认UTF-8 JSON Lines；results可显式选CSV/TSV/HTML文件清单，stderr是诊断和提交标识。
        由调用者重定向导出，不直接写目标文件。CSV/TSV使用双引号字段并防公式，JSONL保留原始文字。
        清单包含快照和结束记录；没有result-end则导出未完成，不是内容/关键词证据报告。
        results默认最多1000项，固定首次读到的快照；截断会明确标记。
        未指定--text时只列文件；文字按原普通文字规则查找，不解释脚本/正则或原软件命令行语法。
        Ctrl+C/等待到期只退出CLI等待，不取消已提交任务。结果不明请先receipt核对。
        退出码：0成功，2参数错误，3任务未完整成功，4等待到期或结果截断，5连接/操作失败，130用户中断。
        此版本尚无原软件CLI语法、原生报告模板导出或CLI重试失败清理入口。
        """;
}
