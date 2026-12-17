using System.Runtime.ExceptionServices;
using Search.Application;
using Search.Contracts;

namespace Search.CoreHost;

// One Host owns one committed exit pipeline; request cancellation cannot stop it.
internal sealed class ExitTransaction
{
    private readonly object gate = new();
    private readonly JobCoordinator coordinator;
    private readonly ReaderRequestDrain readers;
    private readonly Func<Task<bool>> closeReader;
    private readonly Action completed;
    private readonly Action<Exception> pipelineFailed;
    private readonly Func<Task> closeMcp;
    private readonly Guid instanceId;
    private bool committed, coordinatorDrained;
    private int fatalNotified;
    private Task? readerDrain;
    private Task? mcpDrain;
    private Task<bool>? readerClose;
    private Task<ExitState>? pipeline;
    private long attempt;
    internal Exception? LastFailure { get; private set; }
    internal Guid InstanceId => instanceId;
    internal Task<ExitState>? ObservePipeline() { lock (gate) return pipeline; }

    internal ExitTransaction(JobCoordinator coordinator, ReaderRequestDrain readers, Func<Task<bool>> closeReader, Action completed, Action<Exception> pipelineFailed,
        Func<Task>? closeMcp = null)
    {
        this.coordinator = coordinator;
        this.readers = readers;
        this.closeReader = closeReader;
        this.completed = completed;
        this.pipelineFailed = pipelineFailed;
        this.closeMcp = closeMcp ?? (() => Task.CompletedTask);
        instanceId = coordinator.InspectExitWork().InstanceId;
    }

    internal ExitSnapshot Inspect()
    {
        var snapshot = coordinator.InspectExitWork();
        return new(snapshot.InstanceId, snapshot.Generation, snapshot.HasWork);
    }

    internal Task<ExitStatus> CommitAsync(ExitSnapshot expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<ExitState> operation;
        long operationAttempt;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (expected.InstanceId != instanceId) return Task.FromResult(new ExitStatus(instanceId, ExitState.WrongInstance, attempt));
            if (committed) return Task.FromResult(CurrentStatus());
            var result = coordinator.TryCommitExit(new(expected.InstanceId, expected.Generation, expected.HasWork));
            if (result == ExitCommitResult.WorkChanged) return Task.FromResult(new ExitStatus(instanceId, ExitState.WorkChanged, 0));
            if (result != ExitCommitResult.Committed) return Task.FromResult(new ExitStatus(instanceId, ExitState.StateUnknown, 0));
            committed = true;
            operation = StartPipeline();
            operationAttempt = attempt;
        }
        return WaitForReplyAsync(operation, operationAttempt);
    }

    internal ExitStatus Observe(Guid expected)
    {
        lock (gate)
        {
            if (expected != instanceId) return new(instanceId, ExitState.WrongInstance, attempt);
            return CurrentStatus();
        }
    }

    internal Task<ExitStatus> ContinueAsync(Guid expected, long expectedAttempt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<ExitState> operation;
        long operationAttempt;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (expectedAttempt < 1) throw new ArgumentOutOfRangeException(nameof(expectedAttempt));
            if (expected != instanceId) return Task.FromResult(new ExitStatus(instanceId, ExitState.WrongInstance, attempt));
            if (!committed || pipeline is null || expectedAttempt > attempt)
                return Task.FromResult(new ExitStatus(instanceId, ExitState.StateUnknown, attempt));
            if (expectedAttempt < attempt) return Task.FromResult(CurrentStatus());
            if (!pipeline.IsCompleted) operation = pipeline;
            else if (ReadOutcome(pipeline) == ExitState.Completed) return Task.FromResult(new ExitStatus(instanceId, ExitState.Completed, attempt));
            else if (attempt == long.MaxValue) return Task.FromResult(new ExitStatus(instanceId, ExitState.StateUnknown, attempt));
            else operation = StartPipeline();
            operationAttempt = attempt;
        }
        return WaitForReplyAsync(operation, operationAttempt);
    }

    internal Task<ExitStatus> EmergencyAsync()
    {
        Task<ExitState> operation;
        long operationAttempt;
        lock (gate)
        {
            if (!committed)
            {
                coordinator.CommitEmergencyExit();
                committed = true;
                operation = StartPipeline();
            }
            else if (pipeline is null) operation = StartPipeline();
            else if (!pipeline.IsCompleted) operation = pipeline;
            else return Task.FromResult(CurrentStatus());
            operationAttempt = attempt;
        }
        return WaitForReplyAsync(operation, operationAttempt);
    }

    private Task<ExitState> StartPipeline()
    {
        readerDrain ??= readers.Pause();
        if (mcpDrain is null)
        {
            try { mcpDrain = closeMcp() ?? throw new InvalidOperationException("AI 接入关闭状态无法确认。"); }
            catch (Exception error) { mcpDrain = Task.FromException(error); }
        }
        var nextAttempt = checked(attempt + 1);
        var operation = Task.Run(RunPipelineAsync);
        pipeline = operation;
        attempt = nextAttempt;
        _ = operation.ContinueWith(task =>
        {
            if (task.Exception is { } failure) NotifyFatal(failure);
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return operation;
    }

    private async Task<ExitState> RunPipelineAsync()
    {
        try
        {
            var coordinatorTask = DrainCoordinatorAsync();
            ObserveFatal(coordinatorTask);
            var all = Task.WhenAll(coordinatorTask, readerDrain!, mcpDrain!);
            try { await all.ConfigureAwait(false); }
            catch (Exception error)
            {
                ThrowFatal(error);
                if (all.Exception is { } aggregate) ThrowFatal(aggregate);
                throw;
            }
            if (readerClose is null || readerClose.IsCompletedSuccessfully && !readerClose.Result)
                readerClose = Task.Run(async () => await (closeReader() ?? throw new InvalidOperationException("读取组件清理状态无法确认。"))
                    .ConfigureAwait(false));
            if (!await readerClose.ConfigureAwait(false))
                throw new ReaderShutdownPendingException("读取组件尚未停止，请稍后重试退出。");
            completed();
            lock (gate) LastFailure = null;
            return ExitState.Completed;
        }
        catch (Exception error)
        {
            ThrowFatal(error);
            lock (gate) LastFailure = error;
            return ExitState.CleanupFailed;
        }
    }

    private async Task DrainCoordinatorAsync()
    {
        if (coordinatorDrained) return;
        while (true)
        {
            try
            {
                await coordinator.ContinueCommittedShutdownAsync().ConfigureAwait(false);
                coordinatorDrained = true;
                return;
            }
            catch (Exception error) when (error is ExitCleanupInProgressException or ExitCleanupPendingException)
            {
                // A legacy or committed attempt may own the work; observe that exact current attempt before advancing.
                await coordinator.TransferCurrentShutdownFailureAsync().ConfigureAwait(false);
            }
        }
    }

    private ExitStatus CurrentStatus() => new(instanceId, !committed || pipeline is null ? ExitState.StateUnknown :
        !pipeline.IsCompleted ? ExitState.CommittedPending : ReadOutcome(pipeline), attempt);

    private static ExitState ReadOutcome(Task<ExitState> operation)
    {
        try { return operation.GetAwaiter().GetResult(); }
        catch (Exception error) { ThrowFatal(error); throw; }
    }

    private async Task<ExitStatus> WaitForReplyAsync(Task<ExitState> operation, long operationAttempt)
    {
        if (!operation.IsCompleted)
        {
            using var timerStop = new CancellationTokenSource();
            var timer = Task.Delay(TimeSpan.FromSeconds(8), timerStop.Token);
            var winner = await Task.WhenAny(operation, timer).ConfigureAwait(false);
            if (!ReferenceEquals(winner, operation)) return new(instanceId, ExitState.CommittedPending, operationAttempt);
            timerStop.Cancel();
        }
        return new(instanceId, await operation.ConfigureAwait(false), operationAttempt);
    }

    private void ObserveFatal(Task task)
    {
        _ = task.ContinueWith(completedTask =>
        {
            if (completedTask.Exception is { } aggregate &&
                aggregate.Flatten().InnerExceptions.OfType<OutOfMemoryException>().FirstOrDefault() is { } fatal)
                NotifyFatal(fatal);
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void NotifyFatal(Exception failure)
    {
        if (Interlocked.Exchange(ref fatalNotified, 1) == 0) pipelineFailed(failure);
    }
    private static void ThrowFatal(Exception error)
    {
        if (error is OutOfMemoryException) ExceptionDispatchInfo.Capture(error).Throw();
        if (error is AggregateException aggregate)
            foreach (var failure in aggregate.Flatten().InnerExceptions)
                if (failure is OutOfMemoryException) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}



