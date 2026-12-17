using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    // The task belongs to this Run and stays reachable through runs/Completion until cleanup finishes.
    private Task BeginRetirement(Run run)
    {
        if (run.RetirementTask is not null) return run.RetirementTask;
        run.Retiring = true;
        if (ExecutionContext.IsFlowSuppressed()) run.RetirementTask = Task.Run(() => RetireAsync(run));
        else { using (ExecutionContext.SuppressFlow()) run.RetirementTask = Task.Run(() => RetireAsync(run)); }
        return run.RetirementTask;
    }

    private async Task RetireAsync(Run run)
    {
        var callbacksObserved = false;
        try
        {
            await run.Registration.Task.ConfigureAwait(false);
            if (run.Info.Request.LinkedScan is not null) LinkedScans?.Retire(run.Info.Id);
            await run.ObserveCallbacksAsync(run.CallbackTasks()).ConfigureAwait(false);
            Task[] finalCallbacks;
            await writerAdmission.WaitAsync().ConfigureAwait(false);
            try
            {
                bool confirmFacts;
                lock (gate) confirmFacts = run.StorageFailure is not null;
                JobInfo? committed = null;
                Exception? readFailure = null;
                if (confirmFacts)
                {
                    try { committed = store.GetJob(run.Info.Id); }
                    catch (Exception error) when (error is not OutOfMemoryException) { readFailure = error; }
                }
                JobInfo? final = null;
                lock (gate)
                {
                    var safeFacts = run.StorageFailure is null;
                    if (confirmFacts && committed is not null && committed.Id == run.Info.Id && committed.CommandId == run.Info.CommandId &&
                        committed.LastSequence >= run.Info.LastSequence)
                    {
                        run.Info = WithFacts(run.Info, committed);
                        unsavedFailures[run.Info.Id] = run.Info;
                        safeFacts = true;
                    }
                    if (readFailure is not null && run.StorageFailure is { } primary)
                        primary.Data["FailureStateReadFailure"] = readFailure;
                    if (run.UnrepresentablePaths && !run.StopRequested && !run.Cancellation.IsCancellationRequested)
                        run.Failure ??= "存在无法安全识别的文件名，其他文件已继续扫描；请检查扫描范围。";
                    var status = run.Failure is not null ? JobStatus.Failed
                        : run.StopRequested || run.Cancellation.IsCancellationRequested ? JobStatus.Stopped
                        : run.Info.Status is JobStatus.Stopped or JobStatus.Failed ? run.Info.Status
                        : run.Info.Issues > 0 ? JobStatus.CompletedWithIssues : JobStatus.Completed;
                    if (safeFacts && !run.RegistrationWriteFailed && (run.RegistrationSaved || run.StopRequested))
                    {
                        var finalError = run.Failure ?? run.Info.Error;
                        if (run.DiscoveryCleanupFailure is { } cleanup)
                            finalError = LegacySnapshotCleanup.AddToFailureReason(finalError ?? "扫描已停止。", cleanup);
                        if (run.Failure is not null) run.Failure = finalError;
                        final = run.Info with { Status = status, Finished = DateTimeOffset.UtcNow, Discovered = Math.Max(run.Info.Discovered, run.Discovered), Error = finalError };
                    }
                }
                try
                {
                    if (final is not null)
                    {
                        Persist(run, final);
                        JobInfo? stopped = null;
                        lock (gate)
                            if (run.StopRequested && run.Failure is null && run.Info.Status == JobStatus.Stopping)
                                stopped = run.Info with { Status = JobStatus.Stopped, Finished = DateTimeOffset.UtcNow };
                        // Stop may win while a completion write is blocked; persist that newer intent before retiring.
                        if (stopped is not null) Persist(run, stopped);
                    }
                }
                catch (Exception) when (storageFailure is not null) { }
                lock (gate) finalCallbacks = run.CloseCallbacks();
            }
            finally { writerAdmission.Release(); }
            await run.ObserveCallbacksAsync(finalCallbacks).ConfigureAwait(false);
            callbacksObserved = true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            run.RecordCallbackFailure(error);
            lock (gate)
            {
                run.Failure ??= FailureMessage(error);
                run.Info = run.Info with { Status = JobStatus.Failed, Error = run.Failure };
                unsavedFailures[run.Info.Id] = run.Info;
            }
        }
        finally
        {
            if (!callbacksObserved) await run.ObserveCallbacksAsync(run.CloseCallbacks()).ConfigureAwait(false);
            try { run.Dispose(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                run.RecordCallbackFailure(error);
                lock (gate)
                {
                    run.Failure ??= FailureMessage(error);
                    run.Info = run.Info with { Status = JobStatus.Failed, Error = run.Failure };
                    unsavedFailures[run.Info.Id] = run.Info;
                }
            }
            lock (gate)
            {
                if (storageFailure is not null && run.CallbackFailure is { } callbackError)
                    RecordCancellationDiagnostic(storageFailure, callbackError);
                if (runs.TryGetValue(run.Info.Id, out var current) && ReferenceEquals(current, run)) runs.Remove(run.Info.Id);
                if (ReferenceEquals(active, run)) Volatile.Write(ref active, null);
                run.Completion.TrySetResult();
                try { StartNext(); }
                catch (Exception) when (storageFailure is not null) { }
            }
        }
    }

    private static void RecordCancellationDiagnostic(Exception primary, Exception callback)
    {
        var previous = primary.Data["CancellationCallbackFailure"] as Exception;
        if (previous is null) primary.Data["CancellationCallbackFailure"] = callback;
        else if (!Includes(previous, callback)) primary.Data["CancellationCallbackFailure"] = new AggregateException(previous, callback);

        static bool Includes(Exception value, Exception expected) => ReferenceEquals(value, expected) ||
            value is AggregateException aggregate && aggregate.InnerExceptions.Any(inner => Includes(inner, expected)) ||
            value.InnerException is { } cause && Includes(cause, expected);
    }

    private sealed partial class Run
    {
        private readonly object cancellationGate = new();
        private Task? sourceCancellationTask, savingCancellationTask;
        private readonly HashSet<Task> observedCallbacks = [];
        private bool callbacksClosed;
        public bool Retiring;
        public bool ExecutionStarted;
        public Task? RetirementTask;
        public Exception? StorageFailure;
        public Exception? CallbackFailure { get; private set; }
        public bool CallbacksClosed { get { lock (cancellationGate) return callbacksClosed; } }

        public Task CancelSource(out bool first)
        {
            lock (cancellationGate)
            {
                first = !callbacksClosed && sourceCancellationTask is null;
                if (first) sourceCancellationTask = Cancellation.CancelAsync();
                return sourceCancellationTask ?? Task.CompletedTask;
            }
        }

        public Task CancelSaving()
        {
            lock (cancellationGate)
            {
                if (!callbacksClosed) savingCancellationTask ??= SavingFailed.CancelAsync();
                return savingCancellationTask ?? Task.CompletedTask;
            }
        }

        public Task[] CallbackTasks()
        { lock (cancellationGate) return Tasks(); }
        public Task[] CloseCallbacks()
        { lock (cancellationGate) { callbacksClosed = true; return Tasks(); } }
        private Task[] Tasks() => new[] { savingCancellationTask, sourceCancellationTask }.OfType<Task>().ToArray();

        public async Task ObserveCallbacksAsync(Task[] tasks)
        {
            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                foreach (var task in tasks)
                {
                    bool observe;
                    lock (cancellationGate) observe = observedCallbacks.Add(task);
                    if (observe && task.Exception is { } failure) RecordCallbackFailure(failure);
                }
            }
        }
        public void RecordCallbackFailure(Exception error)
        {
            lock (cancellationGate)
                if (CallbackFailure is null) CallbackFailure = error;
                else if (!ReferenceEquals(CallbackFailure, error)) CallbackFailure = new AggregateException(CallbackFailure, error);
        }
    }
}
