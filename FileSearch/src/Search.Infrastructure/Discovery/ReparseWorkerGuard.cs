using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Search.Infrastructure.Discovery;

/// <summary>Owns only the trusted helper supplied by its future launcher. Never accepts a PID.</summary>
internal sealed partial class ReparseWorkerGuard
{
    private readonly object gate = new();
    private readonly SafeJobHandle job;
    private Process? owned;
    private bool assigned, released;
    private int exitWaits;

    internal ReparseWorkerGuard()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid) { job.Dispose(); throw Failure(); }
        try
        {
            var limits = new ExtendedLimits
            {
                Basic = new BasicLimits { Flags = 0x2000 | 0x8 | 0x100, ActiveProcesses = 1 },
                ProcessMemory = (UIntPtr)(256UL * 1024 * 1024)
            };
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()) ||
                !QueryInformationJobObject(job, 9, out var actual, (uint)Marshal.SizeOf<ExtendedLimits>(), IntPtr.Zero) ||
                actual.Basic.Flags != limits.Basic.Flags || actual.Basic.ActiveProcesses != 1 ||
                actual.ProcessMemory != limits.ProcessMemory) throw Failure();
        }
        catch { job.Dispose(); throw; }
    }

    // Ownership transfers even when assignment fails: StopAsync/TryRelease retain supervision.
    // Caller must launch only immutable trusted product assets and send no native-read command before success.
    internal bool AssignOwned(Process helper)
    {
        ArgumentNullException.ThrowIfNull(helper);
        lock (gate)
        {
            if (released || owned is not null || nativeProcess is not null || workerAssets is not null) throw new InvalidOperationException("工作进程所有权不能重复设置。");
            owned = helper;
            assigned = AssignProcessToJobObject(job, helper.Handle) &&
                IsProcessInJob(helper.Handle, job, out var inside) && inside;
            return assigned;
        }
    }

    internal void VerifyAssigned()
    {
        lock (gate)
        {
            if (nativeProcess is { IsInvalid: false })
            {
                if (released || !assigned || WaitForSingleObject(nativeProcess, 0) != 258 ||
                    !IsProcessInJob(nativeProcess.DangerousGetHandle(), job, out var nativeInside) || !nativeInside) throw Failure();
                return;
            }
            if (released || !assigned || owned is null || owned.HasExited ||
                !IsProcessInJob(owned.Handle, job, out var inside) || !inside) throw Failure();
        }
    }

    internal async Task<bool> StopAsync(TimeSpan wait)
    {
        if (wait <= TimeSpan.Zero || wait > TimeSpan.FromSeconds(10)) throw new ArgumentOutOfRangeException(nameof(wait));
        if (HasNativeProcess) return await StopNativeAsync(wait).ConfigureAwait(false);
        Process? helper;
        lock (gate)
        {
            if (released) return true;
            helper = owned;
            if (helper is null) return true;
            if (!helper.HasExited)
            {
                // Termination request is not exit confirmation. Assignment failure still owns the helper.
                if (assigned) _ = TerminateJobObject(job, 1);
                else
                    try { helper.Kill(); }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
            }
            exitWaits++;
        }
        using var deadline = new CancellationTokenSource(wait);
        try
        {
            await helper.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return helper.HasExited;
        }
        catch (OperationCanceledException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
        finally { lock (gate) exitWaits--; }
    }

    // A false result means the caller must retain this guard AND all executable asset leases.
    // Closing a kill-on-close job without confirmed OS exit is deliberately not exposed as Dispose.
    internal bool TryRelease()
    {
        lock (gate)
        {
            if (released) return true;
            if (exitWaits != 0) return false;
            if (nativeProcess is { IsInvalid: false } && WaitForSingleObject(nativeProcess, 0) != 0) return false;
            if (owned is not null && !owned.HasExited) return false;
            workerAssets?.ReturnFrom(this);
            job.Dispose(); owned?.Dispose(); nativeThread?.Dispose(); nativeProcess?.Dispose(); released = true;
            return true;
        }
    }

    private static IOException Failure() => new("链接读取组件的独立进程限制或退出状态无法确认。");
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public UIntPtr Affinity;
        public uint Priority, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters
    { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeJobHandle CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeJobHandle job, int kind, ref ExtendedLimits value, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeJobHandle job, int kind, out ExtendedLimits value, uint size, IntPtr returned);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr process, SafeJobHandle job, [MarshalAs(UnmanagedType.Bool)] out bool inside);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeJobHandle job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
