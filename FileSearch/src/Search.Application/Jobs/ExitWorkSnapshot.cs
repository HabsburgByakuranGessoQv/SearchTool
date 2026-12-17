using System.Runtime.ExceptionServices;

namespace Search.Application;

public readonly record struct ExitWorkSnapshot(Guid InstanceId, long Generation, bool HasWork);
public enum ExitCommitResult { Committed, WorkChanged, AlreadyCommitted }

public sealed class ExitWorkChangedException() : InvalidOperationException("任务状态已变化，请重新检查后退出。");
public sealed class ExitAlreadyCommittedException() : InvalidOperationException("退出已经开始，请等待结束。");
public sealed class ExitCleanupInProgressException() : InvalidOperationException("退出正在处理，请稍后重试。");
public sealed class ExitCleanupPendingException(TimeoutException inner) : TimeoutException("任务清理尚未结束，请稍后重试退出。", inner);

public sealed partial class JobCoordinator
{
    private readonly Guid exitInstanceId = Guid.NewGuid();
    private long exitGeneration;
    private bool shutdownCleanupStarted, shutdownCleanupInProgress;
    private bool exitCommitted, shutdownAttemptForExit;
    private Task<ExceptionDispatchInfo?>? shutdownCleanupTask;
    private bool shutdownCleanupOutcomeObserved;

    private int externalControls;
    private TaskCompletionSource? controlsDrained;

    private IDisposable EnterExternalControl()
    {
        lock (gate)
        {
            if (exitCommitted) throw new ExitAlreadyCommittedException();
            if (externalControls++ == 0) controlsDrained = NewSignal();
            return new ExternalControl(this);
        }
    }

    private void LeaveExternalControl()
    {
        lock (gate)
        {
            if (--externalControls == 0) controlsDrained!.TrySetResult();
        }
    }

    private sealed class ExternalControl(JobCoordinator owner) : IDisposable
    {
        private JobCoordinator? owner = owner;
        public void Dispose() => Interlocked.Exchange(ref owner, null)?.LeaveExternalControl();
    }
    // Called under gate before admitting newly cancellable work.
    private void NoteExitWork() => exitGeneration = checked(exitGeneration + 1);

    public ExitWorkSnapshot InspectExitWork()
    {
        lock (gate)
        {
            if (exitCommitted) throw new ExitAlreadyCommittedException();
            return new(exitInstanceId, exitGeneration, preparations.Count != 0 || recoveryPreparations.Count != 0 || runs.Count != 0 || rechecks.Count != 0);
        }
    }

    // Internal emergency shutdown still closes the same admission gate as a confirmed exit.
    public void CommitEmergencyExit()
    {
        lock (gate)
        {
            if (exitCommitted) return;
            exitCommitted = true;
            shuttingDown = true;
            shutdownCompleted = false;
        }
    }
    public ExitCommitResult TryCommitExit(ExitWorkSnapshot expected)
    {
        lock (gate)
        {
            if (exitCommitted) return ExitCommitResult.AlreadyCommitted;
            if (expected.InstanceId != exitInstanceId || expected.Generation != exitGeneration ||
                !expected.HasWork && (preparations.Count != 0 || recoveryPreparations.Count != 0 || runs.Count != 0 || rechecks.Count != 0))
                return ExitCommitResult.WorkChanged;
            exitCommitted = true;
            shuttingDown = true;
            shutdownCompleted = false;
            return ExitCommitResult.Committed;
        }
    }
}







