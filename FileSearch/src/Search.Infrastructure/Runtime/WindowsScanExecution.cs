using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using Search.Application;
using Search.Contracts;
using Search.Infrastructure.Reading;

namespace Search.Infrastructure.Runtime;

[SupportedOSPlatform("windows")]
public sealed class WindowsScanExecution : IScanExecution, IDisposable
{
    private static readonly object Gate = new();
    private static bool leased;
    private static Restoration? pendingOriginal;
    private readonly Func<ProcessPriorityClass> read;
    private readonly Action<ProcessPriorityClass> write;
    private readonly WindowsCpuControl? cpu;
    private readonly SourceReadLimiter? sourceReadLimiter;
    private bool disposed;

    public WindowsScanExecution() : this((SourceReadLimiter?)null) { }
    public WindowsScanExecution(SourceReadLimiter? sourceReadLimiter)
        : this(ReadCurrent, WriteCurrent, new WindowsCpuControl(), sourceReadLimiter) { }

    internal WindowsScanExecution(Func<ProcessPriorityClass> read, Action<ProcessPriorityClass> write)
        : this(read, write, null) { }

    internal WindowsScanExecution(Func<ProcessPriorityClass> read, Action<ProcessPriorityClass> write, WindowsCpuControl? cpu)
        : this(read, write, cpu, null) { }

    internal WindowsScanExecution(Func<ProcessPriorityClass> read, Action<ProcessPriorityClass> write,
        WindowsCpuControl? cpu, SourceReadLimiter? sourceReadLimiter)
    {
        this.read = read ?? throw new ArgumentNullException(nameof(read));
        this.write = write ?? throw new ArgumentNullException(nameof(write));
        this.cpu = cpu;
        this.sourceReadLimiter = sourceReadLimiter;
    }

    public bool SupportsSourceReadLimits => sourceReadLimiter is not null;

    public void Validate(ScanExecutionSettings settings)
    {
        var value = Validated(settings);
        try { cpu?.Validate(value.CpuLimitPercent); }
        catch (Exception error) when (error is not OutOfMemoryException and not ScanExecutionException)
        { throw new ScanExecutionException(error); }
    }

    public IDisposable? EnterPreparation(ScanExecutionSettings settings)
    {
        var value = Validated(settings);
        return AcquireResources(value);
    }

    private ScanExecutionSettings Validated(ScanExecutionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var value = ScanExecutionContract.Copy(settings);
        lock (Gate) ObjectDisposedException.ThrowIf(disposed, this);
        if (value.CpuLimitPercent is not null && cpu is null)
            throw new ScanExecutionException(new InvalidOperationException("CPU control implementation is unavailable."));
        if (value.ReadLimitMegabytesPerSecond is not null && sourceReadLimiter is null)
            throw new ScanExecutionException("读取速度限制暂不可用，请取消限制后重试。", new InvalidOperationException("Source-read control implementation is unavailable."));
        try { sourceReadLimiter?.Validate(value.ReadLimitMegabytesPerSecond); }
        catch (Exception error) when (error is not OutOfMemoryException and not ScanExecutionException)
        { throw new ScanExecutionException("读取速度限制未能生效，请取消限制或重新打开软件后重试。", error); }
        return value;
    }

    private IDisposable? AcquireResources(ScanExecutionSettings settings)
    {
        var cpuScope = AcquireCpu(settings.CpuLimitPercent);
        try
        {
            var readScope = AcquireRead(settings.ReadLimitMegabytesPerSecond);
            return cpuScope is null ? readScope : readScope is null ? cpuScope : new ResourceLease(cpuScope, readScope);
        }
        catch (Exception error)
        {
            var failures = new List<Exception> { error };
            try { cpuScope?.Dispose(); }
            catch (Exception restore) { failures.Add(restore); }
            ThrowFailures(failures);
            throw;
        }
    }

    private IDisposable? AcquireRead(int? megabytesPerSecond)
    {
        try { return sourceReadLimiter?.Enter(megabytesPerSecond) is { } scope ? new ReadLease(scope) : null; }
        catch (Exception error) when (error is not OutOfMemoryException and not ScanExecutionException)
        { throw ReadFailure(error); }
    }

    private static ScanExecutionException ReadFailure(Exception error) =>
        new("读取速度限制未能生效，请取消限制或重新打开软件后重试。", error);

    private IDisposable? AcquireCpu(int? percent)
    {
        try { return cpu?.Acquire(percent) is { } scope ? new CpuLease(scope) : null; }
        catch (Exception error) when (error is not OutOfMemoryException and not ScanExecutionException)
        { throw new ScanExecutionException(error); }
    }

    public IDisposable Enter(ScanExecutionSettings settings)
    {
        var value = Validated(settings);
        var target = value.Priority switch
        {
            ScanExecutionPriority.Low => ProcessPriorityClass.BelowNormal,
            ScanExecutionPriority.Normal => ProcessPriorityClass.Normal,
            ScanExecutionPriority.Elevated => ProcessPriorityClass.AboveNormal,
            _ => throw new ArgumentException("扫描优先级无效。", nameof(settings))
        };
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (leased) throw new InvalidOperationException("已有扫描正在使用运行优先级。");
            if (pendingOriginal is { } pending)
            {
                pending.Restore();
                pendingOriginal = null;
            }
            var resourceScope = AcquireResources(value);
            Restoration? original = null;
            try
            {
                original = new Restoration(read, write, read());
                write(target);
                Verify(read(), target);
                leased = true;
                return new Lease(original, resourceScope);
            }
            catch (Exception error)
            {
                var failures = new List<Exception> { error };
                try { original?.Restore(); }
                catch (Exception restore) { pendingOriginal = original; failures.Add(restore); }
                try { resourceScope?.Dispose(); }
                catch (Exception restore) { failures.Add(restore); }
                if (failures.Count > 1) throw new AggregateException("无法设置扫描占用，且原设置未能完整恢复。", failures);
                throw;
            }
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (disposed) return;
            if (leased) throw new InvalidOperationException("已有扫描正在使用运行设置。");
            var failures = new List<Exception>();
            try
            {
                pendingOriginal?.Restore();
                pendingOriginal = null;
            }
            catch (Exception error) { failures.Add(error); }
            try { cpu?.Dispose(); }
            catch (Exception error) { failures.Add(error); }
            ThrowFailures(failures);
            disposed = true;
        }
    }

    private static void ThrowFailures(List<Exception> failures)
    {
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1) throw new AggregateException("扫描运行设置未能完整恢复。", failures);
    }

    internal static ProcessPriorityClass ReaderPriority
    {
        get
        {
            return ReadCurrent() switch
            {
                ProcessPriorityClass.Idle or ProcessPriorityClass.BelowNormal => ProcessPriorityClass.BelowNormal,
                ProcessPriorityClass.AboveNormal or ProcessPriorityClass.High or ProcessPriorityClass.RealTime => ProcessPriorityClass.AboveNormal,
                _ => ProcessPriorityClass.Normal
            };
        }
    }

    private static ProcessPriorityClass ReadCurrent()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return process.PriorityClass;
    }

    private static void WriteCurrent(ProcessPriorityClass priority)
    {
        using var process = Process.GetCurrentProcess();
        process.PriorityClass = priority;
    }

    private static void Verify(ProcessPriorityClass actual, ProcessPriorityClass expected)
    {
        if (actual != expected) throw new InvalidOperationException("扫描优先级未能生效。");
    }

    private sealed record Restoration(Func<ProcessPriorityClass> Read, Action<ProcessPriorityClass> Write, ProcessPriorityClass Original)
    {
        public void Restore()
        {
            if (Read() == Original) return;
            Write(Original);
            Verify(Read(), Original);
        }
    }

    private sealed class Lease(Restoration original, IDisposable? resourceScope) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            lock (Gate)
            {
                if (disposed) return;
                disposed = true;
                var failures = new List<Exception>();
                try { original.Restore(); }
                catch (Exception error) { pendingOriginal = original; failures.Add(error); }
                finally { leased = false; }
                try { resourceScope?.Dispose(); }
                catch (Exception error) { failures.Add(error); }
                ThrowFailures(failures);
            }
        }
    }

    private sealed class CpuLease(IDisposable scope) : IDisposable
    {
        public void Dispose()
        {
            try { scope.Dispose(); }
            catch (Exception error) when (error is not OutOfMemoryException and not ScanExecutionException)
            { throw new ScanExecutionException(error); }
        }
    }

    private sealed class ResourceLease(IDisposable cpuScope, IDisposable readScope) : IDisposable
    {
        public void Dispose()
        {
            var failures = new List<Exception>();
            try { readScope.Dispose(); } catch (Exception error) { failures.Add(error); }
            try { cpuScope.Dispose(); } catch (Exception error) { failures.Add(error); }
            ThrowFailures(failures);
        }
    }

    private sealed class ReadLease(IDisposable scope) : IDisposable
    {
        public void Dispose()
        {
            try { scope.Dispose(); }
            catch (Exception error) when (error is not OutOfMemoryException and not ScanExecutionException)
            { throw ReadFailure(error); }
        }
    }
}

public sealed class ScanExecutionException : InvalidOperationException
{
    internal ScanExecutionException(Exception inner)
        : base("处理器用量限制未能生效，请取消限制或重新打开软件后重试。", inner) { }
    internal ScanExecutionException(string message, Exception inner) : base(message, inner) { }
}
