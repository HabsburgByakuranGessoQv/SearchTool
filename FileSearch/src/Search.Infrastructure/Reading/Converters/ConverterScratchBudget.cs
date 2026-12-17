using Search.Contracts;
using Search.Infrastructure.WindowsSandbox;

namespace Search.Infrastructure.Reading.Converters;

// Opt-in converter policy, deliberately not a change to other readers' staging.
// Polling detects abuse but is not an atomic filesystem quota. Keep execution
// closed until that residual disk-exhaustion risk has an accepted solution.
internal static class ConverterScratchBudget
{
    internal const int MaximumEntries = 64;
    internal const long MaximumGeneratedBytes = 64L * 1024 * 1024;

    internal static async Task<SandboxOutcome> RunAsync(SandboxProcess sandbox, string executable,
        string[] arguments, string input, long inputBytes, string output, CancellationToken token)
    {
        Check(sandbox.ScratchDirectory, input, inputBytes);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var stopMonitor = new CancellationTokenSource();
        Exception? budgetFailure = null;
        async Task MonitorAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(25, stopMonitor.Token).ConfigureAwait(false);
                    Check(sandbox.ScratchDirectory, input, inputBytes);
                }
            }
            catch (OperationCanceledException) when (stopMonitor.IsCancellationRequested) { }
            catch (Exception error)
            {
                budgetFailure = error;
                try { run.Cancel(); }
                catch (Exception cancellation) { budgetFailure = new AggregateException(error, cancellation); }
            }
        }
        var monitor = MonitorAsync();
        SandboxOutcome? outcome = null;
        Exception? executionFailure = null;
        try
        {
            outcome = await sandbox.RunCleanAsync(executable, arguments, output, ExternalConverterContract.MaximumDuration,
                run.Token, ExternalConverterContract.MaximumOutputBytes).ConfigureAwait(false);
        }
        catch (Exception error) { executionFailure = error; }
        finally
        {
            stopMonitor.Cancel();
            await monitor.ConfigureAwait(false); // observe every monitor failure before publication
        }
        if (budgetFailure is not null)
            throw new IOException("转换器暂存目录超限或无法安全检查，执行已取消且不发布输出。",
                executionFailure is null ? budgetFailure : new AggregateException(budgetFailure, executionFailure));
        if (executionFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(executionFailure).Throw();
        token.ThrowIfCancellationRequested();
        Check(sandbox.ScratchDirectory, input, inputBytes);
        return outcome ?? throw new IOException("转换器没有执行回执。");
    }

    internal static void Check(string directory, string input, long inputBytes)
    {
        if (inputBytes is < 0 or > ExternalConverterContract.MaximumSourceBytes)
            throw new ArgumentOutOfRangeException(nameof(inputBytes));
        var root = new DirectoryInfo(directory);
        if ((root.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
            throw new IOException("转换器暂存根无效。");
        var count = 0; var foundInput = false; long generated = 0;
        // No recursion: subdirectories are refused, so changing links can never
        // make this monitor traverse arbitrary source or system directories.
        foreach (var item in root.EnumerateFileSystemInfos())
        {
            if (++count > MaximumEntries) throw new IOException("转换器暂存项数量超过限制。");
            if ((item.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0)
                throw new IOException("转换器不能创建子目录、链接或非驻留暂存项。");
            var length = new FileInfo(item.FullName).Length;
            if (string.Equals(item.FullName, input, StringComparison.OrdinalIgnoreCase))
            {
                if (foundInput || length != inputBytes) throw new IOException("转换器暂存输入已变化。");
                foundInput = true;
            }
            else
            {
                if (length < 0 || length > MaximumGeneratedBytes - generated)
                    throw new IOException("转换器全部辅助文件超过64MiB预算。");
                generated += length;
            }
        }
        if (!foundInput) throw new IOException("转换器暂存输入缺失。");
    }
}
