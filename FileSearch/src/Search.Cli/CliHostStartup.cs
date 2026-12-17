using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Search.Client;

namespace Search.Cli;

// Explicit opt-in only. It never kills a process, clears locks, changes the data
// directory, supplies desktop authority, or automatically restarts a pinned peer.
internal static class CliHostStartup
{
    internal static async Task EnsureAsync(SearchClient client, CliPeerPin peer, string executable, string dataDirectory,
        Action<object> notice, CancellationToken token)
    {
        try
        {
            if (!await client.CallAsync<bool>("ping", new { }, token, connectTimeoutMilliseconds: 500).ConfigureAwait(false))
                throw new IOException("扫描组件未报告就绪，未启动替代进程。");
            notice(new { kind = "host-attached", startedByCli = false });
            return;
        }
        catch (TimeoutException) when (peer.MayStartBeforePinning)
        {
            // No verified peer ever answered. A foreign or stalled pinned peer is
            // not a reason to replace it or bypass the Host's exclusive writer lock.
        }
        token.ThrowIfCancellationRequested();
        executable = LocalEndpoint.ValidateDataDirectory(executable);
        dataDirectory = LocalEndpoint.ValidateDataDirectory(dataDirectory);
        using var image = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        token.ThrowIfCancellationRequested();
        var processId = StartDetached(executable, dataDirectory);
        notice(new { kind = "host-start-requested", processId,
            message = "后台Host独立运行；退出CLI不会强退Host。可在同一软件包桌面查看和正常退出。" });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                try
                {
                    if (!await client.CallAsync<bool>("ping", new { }, deadline.Token, connectTimeoutMilliseconds: 500).ConfigureAwait(false))
                        throw new IOException("扫描组件未报告就绪。");
                    notice(new { kind = "host-ready", message = "同包Host已就绪；并发启动时可能连接到先取得写锁的同包进程。" });
                    return;
                }
                catch (TimeoutException) when (peer.MayStartBeforePinning)
                {
                    // A concurrent same-package Host may own the writer lock; try
                    // attaching, but never launch a second replacement in this call.
                    await Task.Delay(250, deadline.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new TimeoutException("等待Host就绪超时，未提交操作；启动的后台进程可能仍在运行，请用同包桌面核对。", error); }
    }

    private static uint StartDetached(string executable, string dataDirectory)
    {
        // Process.Start on Windows can inherit the caller's redirected standard streams.
        // A long-lived Host must release the CLI caller's pipelines when the CLI exits.
        const uint createNoWindow = 0x08000000;
        var command = new StringBuilder(QuotePath(executable));
        command.Append(" --data ").Append(QuotePath(dataDirectory));
        var startup = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfo>() };
        if (!CreateProcessW(executable, command, IntPtr.Zero, IntPtr.Zero, false, createNoWindow, IntPtr.Zero,
            Path.GetDirectoryName(executable)!, ref startup, out var started))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using var process = new SafeProcessHandle(started.Process, ownsHandle: true);
        using var thread = new SafeWaitHandle(started.Thread, ownsHandle: true);
        return started.ProcessId;
    }

    private static string QuotePath(string path)
    {
        if (path.Contains('"')) throw new ArgumentException("程序或数据位置包含无效引号。");
        var trailingSlashes = path.Length - path.TrimEnd('\\').Length;
        return $"\"{path}{new string('\\', trailingSlashes)}\"";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public ushort Show, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string directory,
        ref StartupInfo startup, out ProcessInformation process);
}
