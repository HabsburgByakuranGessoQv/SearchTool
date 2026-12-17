using Search.Client;
using Search.Infrastructure.Reading;

namespace Search.CoreHost;

// Runs only after the ordinary Host has released its writer lock.
internal static class ReaderRecoveryCommand
{
    private static RecoveryWriterLease? retainedWriter;
    private static LocalContentReader? retainedReader;
    private static Task<bool>? retainedClose;

    internal static async Task<int> RunAsync(string dataDirectory, string? readerAssets)
    {
        string data;
        try
        {
            if (!Path.IsPathFullyQualified(dataDirectory)) throw new ArgumentException("数据位置必须是完整路径。");
            data = LocalEndpoint.ValidateDataDirectory(dataDirectory);
            if (!Directory.Exists(data)) throw new DirectoryNotFoundException();
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("无法找到或访问软件数据位置。");
            return 2;
        }

        var writer = new RecoveryWriterLease();
        retainedWriter = writer;
        try { writer.Open(data); }
        catch (Exception error) when (IsRecoverable(error))
        {
            try { writer.Dispose(); }
            catch { return await RetainAsync("数据锁状态尚未确认，请保持此进程运行。"); }
            Console.Error.WriteLine(error switch
            {
                FileNotFoundException => "没有找到软件数据，请检查所选位置。",
                IOException io when io.HResult == unchecked((int)0x80070020) => "软件仍在运行或数据正在使用，请先退出后重试。",
                UnauthorizedAccessException => "无法访问软件数据，请检查权限。",
                _ => "无法访问软件数据，请检查所选位置。"
            });
            return 2;
        }

        LocalContentReader reader;
        try { reader = new LocalContentReader(readerAssets, null, null, false, data, writer.Writer, prepareRecoveryWorkspace: true); }
        catch (Exception error) when (IsRecoverable(error))
        {
            try { writer.Dispose(); }
            catch { return await RetainAsync("数据锁状态尚未确认，请保持此进程运行。"); }
            Console.Error.WriteLine("无法准备读取空间，请检查软件文件和数据位置。");
            return 1;
        }
        retainedReader = reader;
        Exception? preparationFailure = null;
        try { reader.PrepareRecoveryWorkspace(CancellationToken.None); }
        catch (Exception error) when (IsRecoverable(error)) { preparationFailure = error; }

        Task<bool> closing;
        try { closing = reader.BeginCloseReaderAfterDrained(); }
        catch (Exception error) { closing = Task.FromException<bool>(error); }
        retainedClose = closing;
        bool closed;
        try { closed = await closing.WaitAsync(TimeSpan.FromSeconds(8)); }
        catch (TimeoutException)
        {
            try { Console.Error.WriteLine("正在等待读取空间关闭，请稍候。"); } catch { }
            try { closed = await closing; } catch (Exception) { closed = false; }
        }
        catch (Exception) { closed = false; }
        if (!closed) return await RetainAsync("读取空间状态尚未确认，请保持此进程运行。");
        try { writer.Dispose(); }
        catch (Exception) { return await RetainAsync("数据锁状态尚未确认，请保持此进程运行。"); }
        retainedReader = null; retainedWriter = null; retainedClose = null;
        if (preparationFailure is not null)
        {
            Console.Error.WriteLine("无法准备备用读取空间，原有内容已保留。");
            return 1;
        }
        Console.WriteLine("已检查备用读取空间。若仍提示空间不足，请保留软件数据。");
        return 0;
    }

    private static bool IsRecoverable(Exception error) =>
        error is not OutOfMemoryException and not AccessViolationException and not System.Runtime.InteropServices.SEHException;

    private static async Task<int> RetainAsync(string message)
    {
        try { Console.Error.WriteLine(message); } catch { }
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 1;
    }
}
