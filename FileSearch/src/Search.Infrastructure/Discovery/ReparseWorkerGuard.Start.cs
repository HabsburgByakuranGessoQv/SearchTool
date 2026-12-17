using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Search.Infrastructure.Files;
using SharedLeaseDraft;

namespace Search.Infrastructure.Discovery;

internal sealed partial class ReparseWorkerGuard
{
    private SafeKernelHandle? nativeProcess;
    private SafeKernelHandle? nativeThread;
    private SharedReaderLease.BorrowedLease? workerAssets;
    internal uint ProcessId { get; private set; }
    private bool HasNativeProcess { get { lock (gate) return nativeProcess is { IsInvalid: false }; } }
    internal bool OwnsAssets(SharedReaderLease.BorrowedLease assets) { lock (gate) return ReferenceEquals(workerAssets, assets); }

    internal Task<bool> WaitForNativeExitAsync(TimeSpan wait)
    {
        if (wait <= TimeSpan.Zero || wait > TimeSpan.FromSeconds(10)) throw new ArgumentOutOfRangeException(nameof(wait));
        return StopNativeAsync(wait, terminate: false);
    }

    internal bool ExitedSuccessfully
    {
        get
        {
            lock (gate) return !released && nativeProcess is { IsInvalid: false } && WaitForSingleObject(nativeProcess, 0) == 0 &&
                GetExitCodeProcess(nativeProcess, out var code) && code == 0;
        }
    }

    // Consumes a borrow of product-validated immutable assets, including on creation failure.
    // Caller retains this guard until TryRelease succeeds. Never accepts an arbitrary executable.
    internal void StartSuspended(SharedReaderLease.BorrowedLease assets, string pipeToken, string sessionToken)
    {
        ArgumentNullException.ThrowIfNull(assets);
        if (pipeToken.Length != 32 || sessionToken.Length != 32 || !pipeToken.All(char.IsAsciiHexDigit) ||
            !sessionToken.All(char.IsAsciiHexDigit)) throw new ArgumentException("工作通道标识无效。");
        lock (gate)
        {
            if (released || owned is not null || nativeProcess is not null || workerAssets is not null)
                throw new InvalidOperationException("工作进程不能重复创建。");
            assets.TransferTo(this); workerAssets = assets;
            var root = LocalSourcePathPolicy.Validate(assets.Path);
            var executable = LocalSourcePathPolicy.Validate(Path.Combine(root, "Search.Worker.exe"));
            if (executable.Contains('"')) throw Failure();
            var command = new StringBuilder('"' + executable + "\" reparse-read " + pipeToken + " " +
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + sessionToken);
            IntPtr attributes = IntPtr.Zero, jobs = IntPtr.Zero, childPolicy = IntPtr.Zero, environment = IntPtr.Zero;
            var initialized = false;
            try
            {
                nuint size = 0;
                _ = InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
                if (size == 0 || size > 65536) throw Failure();
                attributes = Marshal.AllocHGlobal(checked((int)size));
                if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref size)) throw Failure();
                initialized = true;
                jobs = Marshal.AllocHGlobal(IntPtr.Size); Marshal.WriteIntPtr(jobs, job.DangerousGetHandle());
                childPolicy = Marshal.AllocHGlobal(sizeof(uint)); Marshal.WriteInt32(childPolicy, 1);
                if (!UpdateProcThreadAttribute(attributes, 0, 0x2000D, jobs, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero) ||
                    !UpdateProcThreadAttribute(attributes, 0, 0x2000E, childPolicy, sizeof(uint), IntPtr.Zero, IntPtr.Zero)) throw Failure();
                // No inherited PATH, runtime hooks, profiler/startup hooks, handles, or user temp directory.
                var system = Environment.SystemDirectory;
                var windows = Directory.GetParent(system)?.FullName ?? throw Failure();
                environment = Marshal.StringToHGlobalUni("PATH=" + root + ";" + system + "\0SystemRoot=" + windows + "\0WINDIR=" + windows + "\0\0");
                var startup = new StartupEx { Startup = new Startup { Size = (uint)Marshal.SizeOf<StartupEx>() }, Attributes = attributes };
                nativeProcess = new SafeKernelHandle(); nativeThread = new SafeKernelHandle();
                if (!CreateProcessW(executable, command, IntPtr.Zero, IntPtr.Zero, false,
                    0x80000 | 0x4 | 0x08000000 | 0x400, environment, root, ref startup, out var created))
                {
                    nativeProcess.Dispose(); nativeThread.Dispose(); nativeProcess = null; nativeThread = null;
                    throw Failure();
                }
                nativeProcess.Adopt(created.Process); nativeThread.Adopt(created.Thread);
                ProcessId = created.ProcessId;
                if (!IsProcessInJob(nativeProcess.DangerousGetHandle(), job, out var inside) || !inside ||
                    !GetProcessMitigationPolicy(nativeProcess, 13, out var policy, sizeof(uint)) ||
                    (policy & 1) == 0 || (policy & 4) != 0) throw Failure();
                assigned = true;
            }
            finally
            {
                if (initialized) DeleteProcThreadAttributeList(attributes);
                if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
                if (jobs != IntPtr.Zero) Marshal.FreeHGlobal(jobs);
                if (childPolicy != IntPtr.Zero) Marshal.FreeHGlobal(childPolicy);
                if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
            }
        }
    }

    internal void ResumeOwned()
    {
        lock (gate)
        {
            if (released || !assigned || nativeProcess is null || nativeThread is null ||
                !IsProcessInJob(nativeProcess.DangerousGetHandle(), job, out var inside) || !inside ||
                ResumeThread(nativeThread) != 1) throw Failure();
            nativeThread.Dispose(); nativeThread = null;
        }
    }

    private async Task<bool> StopNativeAsync(TimeSpan wait, bool terminate = true)
    {
        lock (gate)
        {
            if (released) return true;
            if (nativeProcess is null) return false;
            if (terminate) _ = TerminateJobObject(job, 1);
            exitWaits++;
        }
        try
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                lock (gate)
                {
                    var state = WaitForSingleObject(nativeProcess!, 0);
                    if (state == 0) return true;
                    if (state != 258) return false;
                }
                await Task.Delay(25).ConfigureAwait(false);
            } while (elapsed.Elapsed < wait);
            return false;
        }
        finally { lock (gate) exitWaits--; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Startup
    {
        public uint Size; public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public ushort Show, ReservedSize; public IntPtr ReservedBytes, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)] private struct StartupEx { public Startup Startup; public IntPtr Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInformation { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }
    private sealed class SafeKernelHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal SafeKernelHandle() : base(true) { }
        internal void Adopt(IntPtr value) => SetHandle(value);
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value, nuint size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, IntPtr environment, string directory, ref StartupEx startup, out ProcessInformation process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(SafeKernelHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(SafeKernelHandle process, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMitigationPolicy(SafeKernelHandle process, int kind, out uint value, nuint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeKernelHandle process, out uint code);
}
