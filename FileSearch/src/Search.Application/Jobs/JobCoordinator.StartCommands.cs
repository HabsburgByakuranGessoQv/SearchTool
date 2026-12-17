using System.Runtime.ExceptionServices;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private readonly Dictionary<string, Preparation> preparations = new(StringComparer.Ordinal);

    public async Task<JobInfo> StartAsync(ScanRequest request, string commandId, CancellationToken cancellationToken = default)
    {
        var registration = RegisterStart(commandId, cancellationToken);
        if (registration.Existing is not null) return registration.Existing;
        var preparation = registration.Preparation!;
        if (!registration.Owner) return await AwaitPreparationAsync(preparation, cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? stopping = null;
        try
        {
            stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, preparation.Cancellation.Token);
            preparation.Accepted = await PrepareStartAsync(request, commandId, preparation, stopping.Token).ConfigureAwait(false);
        }
        catch (Exception error) { preparation.Failure = ExceptionDispatchInfo.Capture(error); }
        finally { await FinishPreparationAsync(preparation, stopping).ConfigureAwait(false); }
        return ReadPreparation(preparation);
    }

    public JobInfo Start(ScanRequest request, string commandId)
    {
        var registration = RegisterStart(commandId, CancellationToken.None, checkQueueCapacity: false);
        if (registration.Existing is not null) return registration.Existing;
        var preparation = registration.Preparation!;
        if (!registration.Owner) return AwaitPreparationAsync(preparation, CancellationToken.None).GetAwaiter().GetResult();
        try { preparation.Accepted = StartCore(request, commandId, false, preparation.Cancellation.Token); }
        catch (Exception error) { preparation.Failure = ExceptionDispatchInfo.Capture(error); }
        finally { FinishPreparationAsync(preparation).GetAwaiter().GetResult(); }
        return ReadPreparation(preparation);
    }

    private readonly Dictionary<string, CancellationWrite> cancellationWrites = new(StringComparer.Ordinal);
    private readonly List<Task> cancellationWorkers = [];
    private long controlVersion;
    private bool shutdownCompleted;

    public StartReceipt GetStartReceipt(string commandId) => GetStartReceipt(commandId, CancellationToken.None);

    public StartReceipt GetStartReceipt(string commandId, CancellationToken cancellationToken)
    {
        StartControlContract.ValidateKey(commandId);
        var controls = StartControls();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long version;
            lock (gate)
            {
                var accepted = runs.Values.FirstOrDefault(run => run.Info.CommandId == commandId);
                if (accepted is not null) return new(commandId, StartReceiptState.Accepted, accepted.Info.Id);
                if (cancellationWrites.ContainsKey(commandId))
                    return new(commandId, StartReceiptState.Cancelling);
                version = controlVersion;
            }
            var durable = DurableReceipt(controls.GetStartReceipt(commandId, cancellationToken), commandId);
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (version != controlVersion) continue;
                return MergePreparation(durable);
            }
        }
    }

    public StartReceipt CancelStart(string commandId)
    {
        StartControlContract.ValidateKey(commandId);
        using var control = EnterExternalControl();
        var controls = StartControls();
        var receipt = GetStartReceipt(commandId);
        if (receipt.State is StartReceiptState.Accepted or StartReceiptState.Cancelled)
        {
            lock (gate)
            {
                if (cancellationWrites.TryGetValue(commandId, out var completed) && completed.Failure is not null)
                {
                    if (completed.Failure.SourceException is OutOfMemoryException) completed.Failure.Throw();
                    cancellationWrites.Remove(commandId);
                    controlVersion++;
                }
            }
            return receipt;
        }
        CancellationWrite write;
        Preparation? pending;
        var ownsAdmission = writerAdmission.Wait(0);
        var defer = false;
        try
        {
            lock (gate)
            {
                if (cancellationWrites.TryGetValue(commandId, out var previous) && previous.Failure is null)
                    return new(commandId, StartReceiptState.Cancelling);
                if (previous?.Failure?.SourceException is OutOfMemoryException) previous.Failure.Throw();
                if (!cancellationWrites.ContainsKey(commandId) && cancellationWrites.Count >= MaximumQueued)
                    throw new InvalidOperationException("等待取消的准备已满，请稍后重试。");
                write = new CancellationWrite(commandId) { Deferred = previous?.Deferred == true };
                cancellationWrites[commandId] = write;
                controlVersion++;
                preparations.TryGetValue(commandId, out pending);
            }
            while (!ownsAdmission)
            {
                lock (gate) defer = !shutdownCompleted && active?.NeedsRecovery == true;
                if (defer) break;
                ownsAdmission = writerAdmission.Wait(25);
            }
            if (!defer)
            {
                var decision = CommitCancellation(write, controls);
                write.Failure?.Throw();
                if (decision?.State == StartReceiptState.Cancelled && pending is not null) _ = pending.Cancel(out _);
            }
            else
            {
                // Only recovery needs a deferred barrier; ordinary short writes retain commit-before-cancel semantics.
                lock (gate) write.Deferred = true;
                try
                {
                    if (pending is not null) _ = pending.Cancel(out _);
                    Task worker;
                    if (ExecutionContext.IsFlowSuppressed()) worker = Task.Run(() => CommitCancellationAsync(write, controls));
                    else { using (ExecutionContext.SuppressFlow()) worker = Task.Run(() => CommitCancellationAsync(write, controls)); }
                    lock (gate)
                    {
                        write.Worker = worker;
                        cancellationWorkers.RemoveAll(task => task.IsCompletedSuccessfully);
                        cancellationWorkers.Add(worker);
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    lock (gate) { write.Failure = ExceptionDispatchInfo.Capture(error); controlVersion++; }
                    write.Completion.TrySetResult();
                    throw;
                }
            }
        }
        finally { if (ownsAdmission) writerAdmission.Release(); }
        return GetStartReceipt(commandId);
    }

    private async Task CommitCancellationAsync(CancellationWrite write, IStartCommandStore controls)
    {
        var admitted = false;
        try
        {
            await writerAdmission.WaitAsync().ConfigureAwait(false);
            admitted = true;
            CommitCancellation(write, controls);
        }
        catch (Exception error)
        {
            lock (gate)
            {
                if (cancellationWrites.TryGetValue(write.CommandId, out var current) && ReferenceEquals(current, write))
                {
                    write.Failure = ExceptionDispatchInfo.Capture(error);
                    controlVersion++;
                }
            }
            throw;
        }
        finally
        {
            if (admitted) writerAdmission.Release();
            write.Completion.TrySetResult();
        }
    }

    private StartReceipt? CommitCancellation(CancellationWrite write, IStartCommandStore controls)
    {
        try
        {
            var receipt = DurableReceipt(controls.CancelStart(write.CommandId), write.CommandId);
            if (receipt.State == StartReceiptState.Unknown) throw new InvalidOperationException("本次准备取消尚未保存，请重试。");
            lock (gate)
            {
                cancellationWrites.Remove(write.CommandId);
                controlVersion++;
            }
            return receipt;
        }
        catch (OutOfMemoryException error)
        {
            lock (gate) { write.Failure = ExceptionDispatchInfo.Capture(error); controlVersion++; }
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (error is AggregateException aggregate &&
                aggregate.Flatten().InnerExceptions.OfType<OutOfMemoryException>().FirstOrDefault() is { } fatal)
            {
                lock (gate) { write.Failure = ExceptionDispatchInfo.Capture(fatal); controlVersion++; }
                ExceptionDispatchInfo.Capture(fatal).Throw();
            }
            lock (gate)
            {
                write.Failure = ExceptionDispatchInfo.Capture(error);
                controlVersion++;
                if (!write.Deferred && !exitCommitted) cancellationWrites.Remove(write.CommandId);
                else if (IsStorageFailure(error)) StorageFailed(null, error);
            }
            return null;
        }
        finally { write.Completion.TrySetResult(); }
    }

    private IStartCommandStore StartControls() => store as IStartCommandStore ??
        throw new NotSupportedException("当前任务存储不支持确认或取消准备。");

    private static StartReceipt DurableReceipt(StartReceipt receipt, string commandId)
    {
        var value = StartControlContract.Validate(receipt, commandId);
        if (value.State is StartReceiptState.Preparing or StartReceiptState.Cancelling)
            throw new InvalidOperationException("任务存储返回了无效的准备状态。");
        return value;
    }

    private StartReceipt MergePreparation(StartReceipt durable)
    {
        if (durable.State == StartReceiptState.Accepted) return durable;
        if (cancellationWrites.ContainsKey(durable.CommandId)) return durable with { State = StartReceiptState.Cancelling };
        if (!preparations.ContainsKey(durable.CommandId)) return durable;
        return durable with { State = durable.State == StartReceiptState.Cancelled ? StartReceiptState.Cancelling : StartReceiptState.Preparing };
    }

    private void ThrowIfStartCancelledInMemory(string commandId)
    {
        if (cancellationWrites.TryGetValue(commandId, out var write) && write.Deferred)
            throw new StartCommandCanceledException(commandId);
    }

    private void ThrowIfStartCancelled(string commandId, CancellationToken cancellationToken)
    {
        lock (gate) ThrowIfStartCancelledInMemory(commandId);
        if (store is IStartCommandStore controls && DurableReceipt(controls.GetStartReceipt(commandId, cancellationToken), commandId).State == StartReceiptState.Cancelled)
            throw new StartCommandCanceledException(commandId);
    }

    private (Preparation? Preparation, JobInfo? Existing, bool Owner) RegisterStart(string commandId, CancellationToken token, bool checkQueueCapacity = true)
    {
        StartControlContract.ValidateKey(commandId);
        token.ThrowIfCancellationRequested();
        var existing = store.GetJobByCommandId(commandId, token);
        if (existing is not null) return (null, Copy(existing), false);
        ThrowIfStartCancelled(commandId, token);
        lock (gate)
        {
            ThrowIfStartCancelledInMemory(commandId);
            if (preparations.TryGetValue(commandId, out var pending)) return (pending, null, false);
        }
        EnterShortWrite(token);
        try
        {
            existing = store.GetJobByCommandId(commandId, token);
            if (existing is not null) return (null, Copy(existing), false);
            ThrowIfStartCancelled(commandId, token);
            lock (gate)
            {
                EnsureAccepting();
                token.ThrowIfCancellationRequested();
                ThrowIfStartCancelledInMemory(commandId);
                if (preparations.TryGetValue(commandId, out var pending)) return (pending, null, false);
                if (checkQueueCapacity) EnsureQueueCapacity();
                NoteExitWork();
                var preparation = new Preparation(commandId);
                preparations.Add(commandId, preparation);
                controlVersion++;
                return (preparation, null, true);
            }
        }
        finally { writerAdmission.Release(); }
    }

    private sealed class CancellationWrite(string commandId)
    {
        public string CommandId { get; } = commandId;
        public TaskCompletionSource Completion { get; } = NewSignal();
        public ExceptionDispatchInfo? Failure;
        public Task? Worker;
        public bool Deferred;
    }
    private static async Task<JobInfo> AwaitPreparationAsync(Preparation preparation, CancellationToken token)
    {
        await preparation.Completion.Task.WaitAsync(token).ConfigureAwait(false);
        return ReadPreparation(preparation);
    }

    private static JobInfo ReadPreparation(Preparation preparation)
    {
        preparation.Failure?.Throw();
        return Copy(preparation.Accepted ?? throw new InvalidOperationException("准备没有返回受理结果。"));
    }

    private async Task FinishPreparationAsync(Preparation preparation, CancellationTokenSource? stopping = null)
    {
        Task? callbacks;
        lock (gate) callbacks = preparation.CloseCallbacks();
        await preparation.ObserveCallbacksAsync(callbacks).ConfigureAwait(false);
        if (preparation.CallbackFailure is { } callbackError) RecordPreparationCleanupError(preparation, callbackError);
        try { stopping?.Dispose(); }
        catch (Exception error) when (error is not OutOfMemoryException) { RecordPreparationCleanupError(preparation, error); }
        try { preparation.Cancellation.Dispose(); }
        catch (Exception error) when (error is not OutOfMemoryException) { RecordPreparationCleanupError(preparation, error); }
        try
        {
            Task? cancellationBarrier;
            lock (gate) cancellationBarrier = cancellationWrites.TryGetValue(preparation.CommandId, out var write) ? write.Completion.Task : null;
            if (cancellationBarrier is not null) await cancellationBarrier.ConfigureAwait(false);
            // A committed cancellation remains authoritative; durable reads cannot own the task-state gate.
            if (preparation.Failure is not null && preparation.Failure.SourceException is not StartCommandCanceledException &&
                store is IStartCommandStore controls)
            {
                try
                {
                    // A failed reconciliation leaves the original failure uncertain; the durable receipt remains available later.
                    // shortcut: legacy synchronous stores can still block; implement the token-aware overload to bound the read.
                    using var receiptDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    if (DurableReceipt(controls.GetStartReceipt(preparation.CommandId, receiptDeadline.Token), preparation.CommandId).State == StartReceiptState.Cancelled)
                    {
                        var cancelled = new StartCommandCanceledException(preparation.CommandId);
                        cancelled.Data["PreparationFailure"] = preparation.Failure.SourceException;
                        preparation.Failure = ExceptionDispatchInfo.Capture(cancelled);
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException) { /* Keep the original uncertain failure. */ }
            }
            lock (gate)
            {
                if (preparations.TryGetValue(preparation.CommandId, out var current) && ReferenceEquals(current, preparation))
                {
                    preparations.Remove(preparation.CommandId);
                    controlVersion++;
                }
            }
        }
        finally { preparation.Completion.TrySetResult(); }
    }

    private static void RecordPreparationCleanupError(Preparation preparation, Exception error)
    {
        if (preparation.CleanupFailure is null) preparation.CleanupFailure = error;
        else if (!ReferenceEquals(preparation.CleanupFailure, error))
            RecordCancellationDiagnostic(preparation.CleanupFailure, error);
        if (preparation.Failure is null) preparation.Failure = ExceptionDispatchInfo.Capture(error);
        else preparation.Failure.SourceException.Data["CancellationCallbackFailure"] = error;
    }

    private sealed class Preparation(string commandId)
    {
        internal string CommandId { get; } = commandId;
        internal CancellationTokenSource Cancellation { get; } = new();
        // This signal never faults; owners and followers rethrow the same captured failure after all cleanup finishes.
        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal JobInfo? Accepted;
        internal ExceptionDispatchInfo? Failure;
        private readonly object cancellationGate = new();
        private Task? cancellationTask;
        private bool callbacksClosed;
        private bool callbackFailureObserved;
        internal Exception? CallbackFailure;
        internal Exception? CleanupFailure;
        internal Task Cancel(out bool first)
        {
            lock (cancellationGate)
            {
                first = !callbacksClosed && cancellationTask is null;
                if (first) cancellationTask = Cancellation.CancelAsync();
                return cancellationTask ?? Task.CompletedTask;
            }
        }
        internal Task? CloseCallbacks()
        { lock (cancellationGate) { callbacksClosed = true; return cancellationTask; } }
        internal Task? CallbackTask()
        { lock (cancellationGate) return cancellationTask; }
        internal async Task ObserveCallbacksAsync(Task? callbacks)
        {
            if (callbacks is null) return;
            try { await callbacks.ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                lock (cancellationGate)
                    if (!callbackFailureObserved)
                    {
                        callbackFailureObserved = true;
                        CallbackFailure = callbacks.Exception ?? error;
                    }
            }
        }
    }
}








