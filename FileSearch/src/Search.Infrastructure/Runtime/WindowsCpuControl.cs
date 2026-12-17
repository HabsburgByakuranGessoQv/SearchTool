using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Search.Infrastructure.Runtime;

/// <summary>One Host-lifetime job; concurrent preparation and scan scopes share the strictest cap.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsCpuControl : IDisposable
{
    internal readonly record struct State(uint Flags, uint Rate);
    private readonly object gate = new();
    private readonly HashSet<Lease> scopes = [];
    private readonly Func<State>? read;
    private readonly Action<State>? write;
    private readonly IDisposable? nativeOwner;
    private readonly Exception? unavailable;
    private State? original, pending;
    private bool disposed;

    internal WindowsCpuControl()
    {
        try
        {
            var native = new NativeJob();
            nativeOwner = native;
            read = native.Read;
            write = native.Write;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Basic presets remain usable; an explicit cap must report why it cannot be enforced.
            unavailable = error;
        }
    }

    internal WindowsCpuControl(Func<State> read, Action<State> write)
    {
        this.read = read ?? throw new ArgumentNullException(nameof(read));
        this.write = write ?? throw new ArgumentNullException(nameof(write));
    }

    internal WindowsCpuControl(Exception unavailable) => this.unavailable = unavailable ?? throw new ArgumentNullException(nameof(unavailable));

    internal void Validate(int? percent)
    {
        using var probe = Acquire(percent);
    }

    internal IDisposable? Acquire(int? percent)
    {
        if (percent is < 10 or > 100) throw new ArgumentOutOfRangeException(nameof(percent), "处理器上限应为10到100。");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            RepairPending();
            if (percent is null) return null;
            if (unavailable is not null) throw new InvalidOperationException("当前环境无法设置处理器上限。", unavailable);
            var before = scopes.Count == 0 ? read!() : Target();
            original ??= before;
            var scope = new Lease(this, percent.Value);
            try
            {
                Apply(Target(percent));
                scopes.Add(scope);
                return scope;
            }
            catch (Exception error)
            {
                try
                {
                    Apply(before);
                    if (scopes.Count == 0) original = null;
                }
                catch (Exception rollback)
                {
                    pending = before;
                    throw new AggregateException("无法设置处理器上限，且原设置未能恢复。", error, rollback);
                }
                throw;
            }
        }
    }

    private State Target(int? additional = null)
    {
        var rate = additional is { } percent ? checked((uint)percent * 100) : 10_000u;
        foreach (var scope in scopes) rate = Math.Min(rate, checked((uint)scope.Percent * 100));
        // Never loosen a pre-existing hard cap on our job while adding a request.
        if (original is { } baseline && (baseline.Flags & 5) == 5 && baseline.Rate is > 0 and <= 10_000)
            rate = Math.Min(rate, baseline.Rate);
        return new(5, rate);
    }

    private void Apply(State state)
    {
        if (read!() == state) return;
        write!(state);
        if (read!() != state) throw new InvalidOperationException("处理器上限未能生效。");
    }

    private void RepairPending()
    {
        if (pending is not { } target) return;
        Apply(target);
        pending = null;
        if (scopes.Count == 0) original = null;
    }

    private void Release(Lease scope)
    {
        lock (gate)
        {
            if (!scopes.Remove(scope)) return;
            var target = scopes.Count == 0 ? original!.Value : Target();
            try
            {
                Apply(target);
                pending = null;
                if (scopes.Count == 0) original = null;
            }
            catch
            {
                // The departed request is removed, but its true successor target survives a failed restore.
                pending = target;
                throw;
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            if (scopes.Count != 0) throw new InvalidOperationException("仍有操作正在使用处理器上限。");
            RepairPending();
            nativeOwner?.Dispose();
            disposed = true;
        }
    }

    private sealed class Lease(WindowsCpuControl owner, int percent) : IDisposable
    {
        internal int Percent { get; } = percent;
        public void Dispose() => owner.Release(this);
    }

    private sealed class NativeJob : IDisposable
    {
        private readonly SafeJobHandle job;

        internal NativeJob()
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            job = Native.CreateJobObject(IntPtr.Zero, null);
            Check(!job.IsInvalid, "Create Host CPU job");
            try
            {
                using var process = Process.GetCurrentProcess();
                // Default job flags allow no breakaway. No kill-on-close: the Host itself owns this handle.
                Check(Native.AssignProcessToJobObject(job, process.Handle), "Assign Host CPU job");
                Check(Native.IsProcessInJob(process.Handle, job, out var assigned), "Verify Host CPU job membership");
                if (!assigned) throw new InvalidOperationException("Host CPU job membership could not be verified.");
                _ = Read();
            }
            catch { job.Dispose(); throw; }
        }

        internal State Read()
        {
            Check(Native.QueryInformationJobObject(job, 15, out var state, 8, IntPtr.Zero), "Read Host CPU cap");
            return new(state.Flags, state.Rate);
        }

        internal void Write(State state)
        {
            var value = new Native.CpuRate { Flags = state.Flags, Rate = state.Rate };
            Check(Native.SetInformationJobObject(job, 15, ref value, 8), "Set Host CPU cap");
        }

        public void Dispose() => job.Dispose();
        private static void Check(bool result, string operation)
        {
            if (!result) throw new Win32Exception(Marshal.GetLastWin32Error(), operation);
        }
    }

    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle() : base(true) { }
        protected override bool ReleaseHandle() => Native.CloseHandle(handle);
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct CpuRate { internal uint Flags, Rate; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern SafeJobHandle CreateJobObject(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool AssignProcessToJobObject(SafeJobHandle job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool IsProcessInJob(IntPtr process, SafeJobHandle job, out bool assigned);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool QueryInformationJobObject(SafeJobHandle job, int kind, out CpuRate value, uint size, IntPtr returned);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool SetInformationJobObject(SafeJobHandle job, int kind, ref CpuRate value, uint size);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool CloseHandle(IntPtr handle);
    }
}
