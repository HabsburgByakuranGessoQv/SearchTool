using System.Data.Common;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Search.Contracts;
using Search.Engine;

namespace Search.Application;

/// <summary>One active scan, bounded work and one durable result writer. No UI or format logic.</summary>
public sealed partial class JobCoordinator
{
    private const string SaveFailureMessage = "结果保存失败。请检查磁盘空间和文件夹权限。";
    private const int MaximumQueued = 16;
    private const int CommitSize = 64;
    private readonly IResultStore store;
    private readonly IFileDiscovery discovery;
    private readonly IContentReader reader;
    private readonly IScanExecution? execution;
    private readonly object gate = new();
    private readonly Queue<Run> queued = new();
    private readonly Dictionary<string, Run> runs = new(StringComparer.Ordinal);
    private sealed class RecoveryPreparation { internal bool Stopped; }
    private readonly Dictionary<string, RecoveryPreparation> recoveryPreparations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JobInfo> unsavedFailures = new(StringComparer.Ordinal);
    private readonly List<Run> shutdownLateRuns = [];
    private Run? active;
    private bool shuttingDown;
    private Exception? storageFailure;

    public JobCoordinator(IResultStore store, IFileDiscovery discovery, IContentReader reader, IWordListReader? wordLists = null,
        IFileHasher? fileHasher = null, IScanExecution? execution = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        this.reader = reader ?? throw new ArgumentNullException(nameof(reader));
        this.wordLists = wordLists;
        this.fileHasher = fileHasher;
        this.execution = execution;
        store.MarkInterruptedJobsForRecovery();
    }

    private JobInfo StartCore(ScanRequest request, string commandId, bool resolvedSourceReferences, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        if (commandId.Length > 128)
            throw new ArgumentException("操作标识过长。", nameof(commandId));
        var prior = store.GetJobByCommandId(commandId, cancellationToken);
        if (prior is not null) return Copy(prior);
        EnterShortWrite(cancellationToken);
        try
        {
            lock (gate) EnsureAccepting();
            ThrowIfStartCancelled(commandId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var frozen = PrepareRunRequest(request, requireResolvedSources: !resolvedSourceReferences, cancellationToken);
            lock (gate) EnsureQueueCapacity();
            var candidate = new JobInfo
            {
                Id = Guid.NewGuid().ToString("N"), CommandId = commandId,
                Request = frozen.Request, Started = DateTimeOffset.UtcNow, Status = JobStatus.Queued
            };
            JobInfo persisted;
            using var linkedAdmission = candidate.Request.LinkedScan is null ? null :
                (LinkedScans ?? throw new NotSupportedException("链接授权生产者未配置。")).PrepareStart(candidate);
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                EnsureAccepting();
                ThrowIfStartCancelledInMemory(commandId);
            }
            try { persisted = store.CreateJob(candidate); }
            catch (Exception error) when (IsStorageFailure(error))
            {
                lock (gate) StorageFailed(null, error);
                throw;
            }
            // The store's unique command key remains authoritative beyond RecentJobs' display limit.
            if (persisted.Id != candidate.Id)
                return Copy(persisted);
            var run = new Run(persisted, frozen.Matcher) { RegistrationSaved = true };
            run.Registration.TrySetResult();
            lock (gate)
            {
                runs.Add(run.Info.Id, run);
                controlVersion++;
                if (shuttingDown)
                {
                    shutdownLateRuns.Add(run);
                    _ = SignalStop(run);
                    _ = BeginRetirement(run);
                }
                else { linkedAdmission?.Commit(); queued.Enqueue(run); StartNext(); }
                return Copy(run.Info);
            }
        }
        finally { writerAdmission.Release(); }
    }

    public JobInfo GetJob(string jobId) => GetJob(jobId, CancellationToken.None);

    public JobInfo GetJob(string jobId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!unsavedFailures.ContainsKey(jobId) && runs.TryGetValue(jobId, out var run)) return CopyLive(run.Info);
        }
        JobInfo? durable = null;
        try { durable = store.GetJob(jobId, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (gate) if (!unsavedFailures.ContainsKey(jobId)) throw;
        }
        lock (gate) { cancellationToken.ThrowIfCancellationRequested(); return CopyLive(GetInfo(jobId, durable)); }
    }

    public JobInfo[] ListJobs()
    {
        var recent = store.RecentJobs();
        lock (gate)
        {
            var durable = recent.ToDictionary(job => job.Id, StringComparer.Ordinal);
            // Failure refresh updates values; finish enumerating the live dictionaries first.
            var candidates = recent.Concat(runs.Values.Select(run => run.Info)).Concat(unsavedFailures.Values)
                .DistinctBy(job => job.Id).ToArray();
            return candidates.Select(job => CopyLive(unsavedFailures.TryGetValue(job.Id, out var failed)
                ? RefreshFailedSnapshot(failed, durable.GetValueOrDefault(job.Id))
                : runs.TryGetValue(job.Id, out var run) ? run.Info : job)).ToArray();
        }
    }

    public HistoryPage QueryHistory(HistoryRequest request, CancellationToken cancellationToken = default)
    {
        var page = store.QueryHistory(request, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            var items = page.Items.Select(item =>
            {
                // The summary's counts belong to its SQL read, possibly before this gate was acquired.
                // It has no sequence to refresh the failure cache safely; retain its durable counts.
                if (unsavedFailures.TryGetValue(item.Id, out var failed))
                    return item with { Status = failed.Status };
                var live = runs.TryGetValue(item.Id, out var run) ? run.Info : null;
                return live is null ? item : item with
                {
                    Status = live.Status, Processed = live.Processed, Matches = live.Matches,
                    Issues = live.Issues, Undetermined = live.Undetermined
                };
            }).ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            return page with { Items = items };
        }
    }

    public JobInfo Pause(string jobId) => PauseCore(jobId, null);

    public JobInfo PauseVerified(VerifiedJobCommand command)
    {
        ValidateVerifiedControl(command);
        return PauseCore(command.JobId, command.Started);
    }

    private JobInfo PauseCore(string jobId, DateTimeOffset? expectedStarted)
    {
        using var control = EnterExternalControl();
        EnterShortWrite();
        try
        {
            Run run; JobInfo paused;
            lock (gate)
            {
                if (!runs.TryGetValue(jobId, out run!) || run.Info.Status is not (JobStatus.Running or JobStatus.Pausing or JobStatus.Paused))
                    throw new JobStateException("该任务当前不能暂停。");
                if (expectedStarted is { } expected && run.Info.Started != expected)
                    throw new JobStateException("任务开始身份已变化，本次未提交暂停。");
                if (run.Retiring) throw new JobStateException("任务正在结束，请稍后重试。");
                if (run.PauseRequested) return Copy(run.Info);
                run.PauseRequested = true;
                run.ResumeSignal = NewSignal();
                paused = run.Info with { Status = run.Outstanding == 0 ? JobStatus.Paused : JobStatus.Pausing };
            }
            Persist(run, paused);
            lock (gate) return Copy(run.Info);
        }
        finally { writerAdmission.Release(); }
    }

    public JobInfo Resume(string jobId) => ResumeCore(jobId, requirePausedRun: false);

    // A multi-task pause/resume gesture must never become recovery/restart if
    // another controller stops the task between the desktop's read and submit.
    public JobInfo ResumePaused(string jobId) => ResumeCore(jobId, requirePausedRun: true);

    public JobInfo ResumePausedVerified(VerifiedJobCommand command)
    {
        ValidateVerifiedControl(command);
        using var control = EnterExternalControl();
        return ResumeCore(command.JobId, requirePausedRun: true, expectedStarted: command.Started);
    }

    public JobInfo ResumeRecoveryVerified(VerifiedJobCommand command)
    {
        ValidateVerifiedControl(command);
        using var control = EnterExternalControl();
        RecoveryPreparation preparation;
        lock (gate)
        {
            EnsureAccepting();
            if (recoveryPreparations.ContainsKey(command.JobId))
                throw new JobStateException("任务恢复正在准备，请勿重复提交。");
            if (recoveryPreparations.Count >= MaximumQueued)
                throw new JobStateException("正在准备的任务恢复过多，请稍后重试。");
            preparation = new();
            NoteExitWork();
            recoveryPreparations.Add(command.JobId, preparation);
        }
        try { return ResumeCore(command.JobId, requirePausedRun: false, expectedStarted: command.Started, requireRecoveryOnly: true, preparation: preparation); }
        finally
        {
            lock (gate)
                if (recoveryPreparations.TryGetValue(command.JobId, out var current) && ReferenceEquals(current, preparation))
                    recoveryPreparations.Remove(command.JobId);
        }
    }

    private static void ValidateVerifiedControl(VerifiedJobCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (string.IsNullOrWhiteSpace(command.JobId) || command.Started == default)
            throw new ArgumentException("任务身份无法确认，未提交控制。", nameof(command));
    }

    private JobInfo ResumeCore(string jobId, bool requirePausedRun, DateTimeOffset? expectedStarted = null,
        bool requireRecoveryOnly = false, RecoveryPreparation? preparation = null)
    {
        var info = GetJob(jobId);
        if (expectedStarted is { } initialExpected && info.Started != initialExpected)
            throw new JobStateException("任务开始身份已变化，本次未提交继续。");
        if (requireRecoveryOnly && info.Status is not (JobStatus.RecoveryNeeded or JobStatus.Stopped or JobStatus.Failed))
            throw new JobStateException("任务已不处于可恢复状态，本次未重新启动。");
        Run? repeated = null;
        lock (gate)
        {
            EnsureAccepting();
            if (preparation?.Stopped == true) throw new JobStateException("任务恢复准备期间已收到停止，本次未重新启动。");
            if (recheckStops.ContainsKey(jobId)) throw new JobStateException("任务正在结束，请稍后继续。");
            if (requireRecoveryOnly && runs.ContainsKey(jobId))
                throw new JobStateException("任务已有运行实例，本次未重新启动。");
            if (requirePausedRun && (!runs.TryGetValue(jobId, out var paused) || paused.Retiring || paused.Info.Status != JobStatus.Paused))
                throw new JobStateException("任务已不处于可继续的暂停状态，本次未重新启动。");
            if (expectedStarted is { } firstExpected && runs.TryGetValue(jobId, out var firstRun) && firstRun.Info.Started != firstExpected)
                throw new JobStateException("任务开始身份已变化，本次未提交继续。");
            if (runs.TryGetValue(jobId, out var current) && !current.Retiring && current.Info.Status is JobStatus.Running or JobStatus.Queued)
                repeated = current;
        }
        if (repeated is not null) return AwaitResumeRegistration(repeated);
        // Capability validation precedes both the queued registration and recovery writes.
        var frozen = PrepareRunRequest(info.Request, requireResolvedSources: false);
        Run run;
        bool existingRun;
        lock (gate)
        {
            EnsureAccepting();
            if (preparation?.Stopped == true) throw new JobStateException("任务恢复准备期间已收到停止，本次未重新启动。");
            if (recheckStops.ContainsKey(jobId)) throw new JobStateException("任务正在结束，请稍后继续。");
            existingRun = runs.TryGetValue(jobId, out run!);
            if (requireRecoveryOnly && existingRun)
                throw new JobStateException("任务已有运行实例，本次未重新启动。");
            if (requirePausedRun && (!existingRun || run.Retiring || run.Info.Status != JobStatus.Paused))
                throw new JobStateException("任务暂停状态已变化，本次未重新启动。");
            // Recovery has no live Run yet; its persisted identity was checked above.
            // A paused Run, when present, must still be the one the caller selected.
            if (expectedStarted is { } laterExpected && existingRun && run.Info.Started != laterExpected)
                throw new JobStateException("任务开始身份已变化，本次未提交继续。");
            if (existingRun)
            {
                if (run.Retiring) throw new JobStateException("任务正在结束，请稍后继续。");
                if (run.Info.Status is JobStatus.Running or JobStatus.Queued) repeated = run;
                else if (run.Info.Status is not (JobStatus.Paused or JobStatus.Pausing))
                    throw new JobStateException("任务正在结束，请稍后继续。");
            }
            else
            {
                if (info.Status is not (JobStatus.RecoveryNeeded or JobStatus.Stopped or JobStatus.Failed))
                    throw new JobStateException("该任务已经完成。");
                EnsureQueueCapacity();
                run = new Run(info with { Request = frozen.Request, Status = JobStatus.Queued, Finished = null, Error = null }, frozen.Matcher) { NeedsRecovery = true, IsRecoveryRun = true };
                // Stop/quit owns this Run even while a preceding short write prevents its initial save.
                NoteExitWork();
                runs.Add(jobId, run);
            }
        }
        if (repeated is not null) return AwaitResumeRegistration(repeated);
        var ownsAdmission = false;
        var writingRegistration = false;
        try
        {
            EnterShortWrite();
            ownsAdmission = true;
            JobInfo next;
            lock (gate)
            {
                if (run.StopRequested || run.Retiring || shuttingDown)
                {
                    if (!existingRun)
                    {
                        _ = BeginRetirement(run);
                    }
                    return Copy(run.Info);
                }
                EnsureAccepting();
                if (preparation?.Stopped == true) throw new JobStateException("任务恢复准备期间已收到停止，本次未重新启动。");
                if (expectedStarted is { } finalExpected && run.Info.Started != finalExpected)
                    throw new JobStateException("任务开始身份已变化，本次未提交继续。");
                if (existingRun) NoteExitWork();
                next = run.Info with { Status = existingRun ? JobStatus.Running : JobStatus.Queued };
            }
            if (existingRun) Persist(run, next);
            else
            {
                writingRegistration = true;
                store.UpdateJob(next);
                lock (gate) run.RegistrationSaved = true;
                writingRegistration = false;
            }
            lock (gate)
            {
                if (existingRun)
                {
                    run.PauseRequested = false;
                    run.ResumeSignal.TrySetResult();
                }
                else if (preparation?.Stopped == true)
                {
                    // Stop can arrive while the queued registration is being saved,
                    // before StopCore reaches the Run. Do not start the producer.
                    run.StopRequested = true;
                    run.Info = run.Info with { Status = run.Failure is null ? JobStatus.Stopping : JobStatus.Failed };
                    _ = SignalStop(run);
                    _ = BeginRetirement(run);
                }
                else if (run.StopRequested || run.Cancellation.IsCancellationRequested || run.Retiring || shuttingDown)
                    _ = BeginRetirement(run);
                else { queued.Enqueue(run); StartNext(); }
                return Copy(run.Info);
            }
        }
        catch (Exception error)
        {
            if (!existingRun)
            {
                lock (gate)
                {
                    if (!run.RegistrationSaved)
                    {
                        run.Info = info;
                        run.RegistrationWriteFailed = writingRegistration;
                    }
                    run.RegistrationFailure = ExceptionDispatchInfo.Capture(error);
                    if (writingRegistration) StorageFailed(null, error);
                    _ = BeginRetirement(run);
                }
            }
            throw;
        }
        finally
        {
            if (!existingRun) run.Registration.TrySetResult();
            if (ownsAdmission) writerAdmission.Release();
        }
    }
    private async Task<JobInfo> StopCoreAsync(string jobId, CancellationTokenSource deadline, DateTimeOffset? expectedStarted = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        var running = Volatile.Read(ref active);
        if (expectedStarted is { } activeExpected && running is not null && running.Info.Id == jobId && running.Info.Started != activeExpected)
            throw new JobStateException("任务开始身份已变化，停止结果需核对。");
        var earlyCallbacks = running?.Info.Id == jobId ? SignalStop(running) : null;
        var info = GetJob(jobId, deadline.Token);
        if (expectedStarted is { } infoExpected && info.Started != infoExpected)
            throw new JobStateException("任务开始身份已变化，停止结果需核对。");
        Run? target;
        Exception? initialStorageError;
        lock (gate)
        {
            runs.TryGetValue(jobId, out target);
            if (expectedStarted is { } targetExpected && target is not null && target.Info.Started != targetExpected)
                throw new JobStateException("任务开始身份已变化，停止结果需核对。");
            initialStorageError = target?.StorageFailure;
            if (target is not null && (!target.Retiring || target.Info.Status is
                JobStatus.Queued or JobStatus.Running or JobStatus.Pausing or JobStatus.Paused or JobStatus.Stopping))
            {
                target.StopRequested = true;
                target.Info = target.Info with { Status = target.Failure is null ? JobStatus.Stopping : JobStatus.Failed };
                if (!ReferenceEquals(target, active))
                {
                    RemoveQueued(target);
                    _ = BeginRetirement(target);
                }
            }
        }
        if (target is null)
        {
            if (info.Status is not (JobStatus.Queued or JobStatus.Running or JobStatus.Pausing or JobStatus.Paused or JobStatus.Stopping or JobStatus.RecoveryNeeded))
                return info;
            try { await writerAdmission.WaitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
            { throw new TimeoutException("任务尚未结束，请稍后重试停止。", error); }
            try
            {
                // A concurrent Resume may have reserved this job while the admission slot was busy.
                lock (gate)
                {
                    runs.TryGetValue(jobId, out target);
                    if (expectedStarted is { } admittedExpected && target is not null && target.Info.Started != admittedExpected)
                        throw new JobStateException("任务开始身份已变化，停止结果需核对。");
                }
                if (target is null)
                {
                    var durable = store.GetJob(jobId, deadline.Token) ?? throw new KeyNotFoundException("任务不存在。");
                    if (expectedStarted is { } durableExpected && durable.Started != durableExpected)
                        throw new JobStateException("任务开始身份已变化，停止结果需核对。");
                    if (durable.Status is not (JobStatus.Queued or JobStatus.Running or JobStatus.Pausing or JobStatus.Paused or JobStatus.Stopping or JobStatus.RecoveryNeeded))
                        return Copy(durable);
                    var stopped = durable with { Status = JobStatus.Stopped, Finished = DateTimeOffset.UtcNow, Error = null };
                    try { store.UpdateJob(stopped); }
                    catch (Exception error) { lock (gate) StorageFailed(null, error); throw; }
                    return Copy(stopped);
                }
            }
            finally { writerAdmission.Release(); }
            lock (gate)
            {
                if (!target.Retiring || target.Info.Status is
                    JobStatus.Queued or JobStatus.Running or JobStatus.Pausing or JobStatus.Paused or JobStatus.Stopping)
                {
                    target.StopRequested = true;
                    target.Info = target.Info with { Status = target.Failure is null ? JobStatus.Stopping : JobStatus.Failed };
                    if (!ReferenceEquals(active, target)) { RemoveQueued(target); _ = BeginRetirement(target); }
                }
            }
        }
        var callbacks = ReferenceEquals(target, running) ? earlyCallbacks ?? SignalStop(target) : SignalStop(target);
        ExceptionDispatchInfo? cleanupError = null, callbackError = null;
        var timedOut = false;
        try { await callbacks.WaitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        { timedOut = true; cleanupError = ExceptionDispatchInfo.Capture(new TimeoutException("任务尚未结束，请稍后重试停止。", error)); }
        catch (Exception error) { cleanupError = callbackError = ExceptionDispatchInfo.Capture(error); }
        try { await target.Completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        { timedOut = true; cleanupError = ExceptionDispatchInfo.Capture(new TimeoutException("任务尚未结束，请稍后重试停止。", error)); }
        catch (Exception error) { cleanupError ??= ExceptionDispatchInfo.Capture(error); }
        Exception? knownStorageError;
        lock (gate)
        {
            knownStorageError = target.StorageFailure;
            if (timedOut)
            {
                if (knownStorageError is not null) cleanupError!.SourceException.Data["StorageFailure"] = knownStorageError;
                if (callbackError is not null) RecordCancellationDiagnostic(cleanupError!.SourceException, callbackError.SourceException);
            }
            else if (callbackError is not null && knownStorageError is not null)
                RecordCancellationDiagnostic(knownStorageError, callbackError.SourceException);
        }
        if (timedOut) cleanupError!.Throw();
        if (knownStorageError is not null && !ReferenceEquals(knownStorageError, initialStorageError))
            ExceptionDispatchInfo.Capture(knownStorageError).Throw();
        if (callbackError is not null && knownStorageError is not null) ExceptionDispatchInfo.Capture(knownStorageError).Throw();
        cleanupError?.Throw();
        return GetJob(jobId, deadline.Token);
    }

    public Task ShutdownAsync() => ExecuteShutdownAsync(requireCommitted: false);

    public Task ContinueCommittedShutdownAsync() => ExecuteShutdownAsync(requireCommitted: true);

    // Observes the same attempt without starting or retrying cleanup.
    public async Task ObserveCommittedShutdownAsync()
    {
        Task<ExceptionDispatchInfo?> operation;
        lock (gate)
        {
            if (!exitCommitted) throw new InvalidOperationException("尚未开始退出。");
            if (!shutdownAttemptForExit) throw new InvalidOperationException("退出清理尚未开始。");
            operation = shutdownCleanupTask ?? throw new InvalidOperationException("退出清理尚未开始。");
        }
        (await operation.ConfigureAwait(false))?.Throw();
    }
    // The Host owns the transferred failure until the exit pipeline reports or retries it.
    public async Task TransferCurrentShutdownFailureAsync()
    {
        Task<ExceptionDispatchInfo?> operation;
        lock (gate) operation = shutdownCleanupTask ?? throw new InvalidOperationException("后台清理尚未开始。");
        var failure = await operation.ConfigureAwait(false);
        // The Host retains this failure in its exit pipeline even if its caller disconnects.
        if (failure is not null)
            lock (gate) if (ReferenceEquals(shutdownCleanupTask, operation)) shutdownCleanupOutcomeObserved = true;
        failure?.Throw();
    }
    private async Task ExecuteShutdownAsync(bool requireCommitted)
    {
        Task<ExceptionDispatchInfo?> operation;
        lock (gate)
        {
            if (requireCommitted && !exitCommitted) throw new InvalidOperationException("尚未开始退出。");
            if (shutdownCleanupInProgress || shutdownCleanupTask is { IsCompleted: false })
                throw new ExitCleanupInProgressException();
            if (shutdownCompleted) return;
            var previous = shutdownCleanupTask;
            var mustDeliverPrevious = previous is { IsCompletedSuccessfully: true } && !shutdownCleanupOutcomeObserved &&
                (shutdownAttemptForExit == exitCommitted || previous.Result is not null);
            if (previous is not null && (previous.IsFaulted || previous.IsCanceled || mustDeliverPrevious))
                operation = previous;
            else
            {
                shuttingDown = true;
                shutdownCleanupInProgress = true;
                try
                {
                    var forExit = exitCommitted;
                    operation = shutdownCleanupTask = Task.Run(() => ShutdownAttemptAsync(forExit));
                    shutdownAttemptForExit = forExit;
                    shutdownCleanupOutcomeObserved = false;
                }
                catch { shutdownCleanupInProgress = false; throw; }
            }
        }
        ExceptionDispatchInfo? failure;
        try { failure = await operation.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false); }
        catch (TimeoutException error)
        { throw new ExitCleanupPendingException(error); }
        catch
        {
            lock (gate) if (ReferenceEquals(shutdownCleanupTask, operation)) shutdownCleanupOutcomeObserved = true;
            throw;
        }
        lock (gate) if (ReferenceEquals(shutdownCleanupTask, operation)) shutdownCleanupOutcomeObserved = true;
        failure?.Throw();
    }

    private async Task<ExceptionDispatchInfo?> ShutdownAttemptAsync(bool forExit)
    {
        try { await ShutdownCoreAsync(forExit).ConfigureAwait(false); return null; }
        catch (Exception error) when (error is not OutOfMemoryException) { return ExceptionDispatchInfo.Capture(error); }
        finally { lock (gate) shutdownCleanupInProgress = false; }
    }
    private async Task ShutdownCoreAsync(bool forExit)
    {
        Run[] stoppingRuns;
        RecheckWork[] stoppingRechecks;
        Preparation[] pendingPreparations;
        Task controlsBarrier;
        bool retrySave;
        lock (gate)
        {
            retrySave = shutdownCleanupStarted;
            shutdownCleanupStarted = true;
            shuttingDown = true;
            shutdownCompleted = false;
            stoppingRuns = runs.Values.ToArray();
            stoppingRechecks = rechecks.ToArray();
            pendingPreparations = preparations.Values.ToArray();
            controlsBarrier = externalControls == 0 ? Task.CompletedTask : controlsDrained!.Task;
            queued.Clear();
            foreach (var run in stoppingRuns)
            {
                run.StopRequested = true;
                if (!run.Retiring) run.Info = run.Info with { Status = run.Failure is null ? JobStatus.Stopping : JobStatus.Failed };
                if (!ReferenceEquals(active, run)) _ = BeginRetirement(run);
            }
        }
        static Task RequestCancellation(Func<Task> request)
        {
            try { return request(); }
            catch (Exception error) when (error is not OutOfMemoryException) { return Task.FromException(error); }
        }
        var cancellationTasks = new List<Task>();
        foreach (var preparation in pendingPreparations)
            cancellationTasks.Add(RequestCancellation(() => preparation.Cancel(out _)));
        foreach (var run in stoppingRuns)
            cancellationTasks.Add(RequestCancellation(() => SignalStop(run)));
        foreach (var work in stoppingRechecks)
            cancellationTasks.Add(RequestCancellation(work.CancelAsync));
        ExceptionDispatchInfo? cancellationError = null;
        var drained = Task.WhenAll(stoppingRuns.Select(run => run.Completion.Task)
            .Concat(pendingPreparations.Select(preparation => preparation.Completion.Task)).Append(controlsBarrier).Concat(cancellationTasks)
            .Concat(stoppingRechecks.Select(ObserveRecheckExitAsync)));
        try { await drained.ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            cancellationError = ExceptionDispatchInfo.Capture(error);
            if (drained.Exception is { } failures)
            {
                foreach (var failure in failures.Flatten().InnerExceptions)
                    if (failure is OutOfMemoryException) ExceptionDispatchInfo.Capture(failure).Throw();
                foreach (var failure in failures.Flatten().InnerExceptions)
                    if (!ReferenceEquals(error, failure)) RecordCancellationDiagnostic(error, failure);
            }
        }
        void RememberFailure(Exception? failure)
        {
            if (failure is null) return;
            if (failure is OutOfMemoryException) ExceptionDispatchInfo.Capture(failure).Throw();
            if (failure is AggregateException aggregate)
                foreach (var nested in aggregate.Flatten().InnerExceptions)
                    if (nested is OutOfMemoryException) ExceptionDispatchInfo.Capture(nested).Throw();
            if (cancellationError is null) cancellationError = ExceptionDispatchInfo.Capture(failure);
            else if (!ReferenceEquals(cancellationError.SourceException, failure))
                RecordCancellationDiagnostic(cancellationError.SourceException, failure);
        }
        foreach (var preparation in pendingPreparations)
        {
            RememberFailure(preparation.CallbackFailure);
            RememberFailure(preparation.CleanupFailure);
        }
        // A cancellation may be registered or deferred by an already-admitted control.
        CancellationWrite[] pendingWrites;
        Task[] pendingWorkers;
        lock (gate)
        {
            pendingWrites = cancellationWrites.Values.ToArray();
            pendingWorkers = cancellationWorkers.ToArray();
        }
        await Task.WhenAll(pendingWrites.Select(write => write.Completion.Task)).ConfigureAwait(false);
        var workers = Task.WhenAll(pendingWorkers);
        try { await workers.ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            RememberFailure(error);
            if (workers.Exception is { } failures)
                foreach (var failure in failures.Flatten().InnerExceptions) RememberFailure(failure);
        }
        lock (gate) cancellationWorkers.RemoveAll(task => task.IsCompleted);
        // A CreateJob already admitted before shuttingDown may publish its Run after the first snapshot.
        Run[] lateRuns;
        await writerAdmission.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (gate)
            {
                lateRuns = runs.Values.Concat(shutdownLateRuns).Distinct().ToArray();
                shutdownLateRuns.Clear();
            }
        }
        finally { writerAdmission.Release(); }
        await Task.WhenAll(lateRuns.Select(run => run.Completion.Task)).ConfigureAwait(false);
        var exitRuns = stoppingRuns.Concat(lateRuns).Distinct().ToArray();
        Task[] retirements;
        lock (gate) retirements = exitRuns.Select(run => run.RetirementTask).Where(task => task is not null).Cast<Task>().ToArray();
        var retired = Task.WhenAll(retirements);
        try { await retired.ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            RememberFailure(error);
            if (retired.Exception is { } failures)
            {
                foreach (var failure in failures.Flatten().InnerExceptions)
                    if (failure is OutOfMemoryException) ExceptionDispatchInfo.Capture(failure).Throw();
                foreach (var failure in failures.Flatten().InnerExceptions) RememberFailure(failure);
            }
        }
        foreach (var run in exitRuns) RememberFailure(run.CallbackFailure);
        if (retrySave)
        {
            CancellationWrite[] failed;
            lock (gate)
            {
                failed = cancellationWrites.Values.Where(write => write.Failure is not null).ToArray();
                if (failed.FirstOrDefault(write => write.Failure!.SourceException is OutOfMemoryException) is { } fatal)
                    fatal.Failure!.Throw();
            }
            if (failed.Length != 0)
            {
                await writerAdmission.WaitAsync().ConfigureAwait(false);
                try
                {
                    var controls = StartControls();
                    foreach (var previous in failed)
                    {
                        CancellationWrite write;
                        lock (gate)
                        {
                            if (!cancellationWrites.TryGetValue(previous.CommandId, out var current) ||
                                !ReferenceEquals(current, previous) || current.Failure is null) continue;
                            write = new CancellationWrite(previous.CommandId) { Deferred = true };
                            cancellationWrites[previous.CommandId] = write;
                            controlVersion++;
                        }
                        _ = CommitCancellation(write, controls);
                    }
                }

                finally { writerAdmission.Release(); }
            }
        }
        KeyValuePair<string, JobInfo>[] retry;
        bool retryFailure;
        lock (gate)
        {
            retryFailure = retrySave && (storageFailure is not null || unsavedFailures.Count != 0);
            retry = retryFailure ? unsavedFailures.ToArray() : [];
        }
        if (retryFailure)
        {
            await writerAdmission.WaitAsync().ConfigureAwait(false);
            try
            {
                foreach (var pair in retry)
                {
                    var saved = store.GetJob(pair.Key) ?? throw new IOException("待保存任务不存在。");
                    store.UpdateJob(WithFacts(pair.Value, saved) with { Status = JobStatus.Failed });
                    lock (gate) unsavedFailures.Remove(pair.Key);
                }
                lock (gate) storageFailure = null;
            }

            catch (Exception error) when (error is not OutOfMemoryException) { lock (gate) storageFailure = error; }
            finally { writerAdmission.Release(); }
        }
        lock (gate)
        {
            if (externalControls != 0)
            {
                var pending = new IOException("准备取消尚未保存，请稍后重试退出。");
                if (cancellationError is not null) RecordCancellationDiagnostic(pending, cancellationError.SourceException);
                throw pending;
            }
            if (cancellationWrites.Values.FirstOrDefault(write => write.Failure?.SourceException is OutOfMemoryException) is { } fatalCancellation)
                fatalCancellation.Failure!.Throw();
            if (cancellationWrites.Values.FirstOrDefault(write => write.Failure is not null) is { } failedCancellation)
                throw new IOException("准备取消尚未保存，处理保存问题后请重试退出。", failedCancellation.Failure!.SourceException);
            if (cancellationWrites.Count != 0) throw new IOException("准备取消尚未保存，请稍后重试退出。");
            if (storageFailure is not null)
            {
                if (cancellationError is not null) RecordCancellationDiagnostic(storageFailure, cancellationError.SourceException);
                throw new IOException("保存失败，程序仍保留当前状态。处理保存问题后可再次退出。", storageFailure);
            }
            if (unsavedFailures.Count != 0)
                throw new IOException("任务状态尚未保存，处理保存问题后请重试退出。", cancellationError?.SourceException);
            if (cancellationError is null && forExit) shutdownCompleted = true;
        }
        cancellationError?.Throw();
    }
    public ResultPage Query(PageRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        if (request.PageSize is < 1 or > 100 || request.Boundary < 0)
            throw new ArgumentOutOfRangeException(nameof(request));
        // A slow filter must not hold the task-state gate; the store owns its read synchronization.
        return store.Query(request, cancellationToken);
    }

    public ResultPagePreview QueryFirstPagePreview(PageRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        if (request.PageSize is < 1 or > 100 || request.Boundary < 0 || request.Cursor is not null)
            throw new ArgumentOutOfRangeException(nameof(request));
        if (store is not IFirstPagePreviewStore previews) throw new NotSupportedException("暂不支持首批结果读取。");
        return previews.QueryFirstPagePreview(request, cancellationToken);
    }

    public IssueGroupsResult ReadIssueGroups(IssueGroupsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (store is not IIssueGroupsStore groups) throw new NotSupportedException("暂不支持问题结果统计。");
        return groups.ReadIssueGroups(request, cancellationToken);
    }

    public Task<PreviewResponse> PreviewAsync(PreviewRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Offset < 0 || request.Characters is < 1 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(request));
        ValidatePreviewIdentity(request.ExpectedSourceHash, request.ExpectedProvider);
        PreviewLayoutContract.Validate(request);
        if (request.ExpectedLayoutHash is not null)
            return PreviewVerifiedLayoutAsync(request, cancellationToken);
        var item = store.GetItem(request.JobId, request.ItemId, request.Sequence, cancellationToken) ?? throw new KeyNotFoundException("结果不存在。");
        if (item.MailAttachment is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = MailAttachmentContract.CopyResult(item);
            if (item.Coverage == ReadCoverage.Excluded)
                return Task.FromResult(new PreviewResponse("", request.Offset, false, false, item.Reason ?? "此附件已失效，请重新扫描。", []) { ContentStatus = PreviewContentStatus.NotApplicable });
            if (item.Provider == FileHashContract.Provider)
                return Task.FromResult(PreviewFileHashes(item, request) with { ContentStatus = PreviewContentStatus.NotApplicable });
            if (reader is not IMailAttachmentContentReader mail) throw new NotSupportedException("当前读取组件暂不支持邮件附件预览。");
            return mail.PreviewMailAttachmentAsync(item, request, ResultContentReadOptions.From(GetJob(request.JobId, cancellationToken).Request, item), cancellationToken);
        }
        if (item.ArchiveMember is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Coverage == ReadCoverage.Excluded)
                return Task.FromResult(new PreviewResponse("", request.Offset, false, false, item.Reason ?? "此文件已排除，本次未读取。", []) { ContentStatus = PreviewContentStatus.NotApplicable });
            if (item.Provider == FileHashContract.Provider)
                return Task.FromResult(PreviewFileHashes(item, request) with { ContentStatus = PreviewContentStatus.NotApplicable });
            if (reader is not IArchiveContentReader archives) throw new NotSupportedException("当前读取组件暂不支持压缩包内文件预览。");
            return archives.PreviewArchiveMemberAsync(item, request, ResultContentReadOptions.From(GetJob(request.JobId, cancellationToken).Request, item), cancellationToken);
        }
        RequireCompleteObservation(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (item.Coverage == ReadCoverage.Excluded)
            return Task.FromResult(new PreviewResponse("", request.Offset, false, false, item.Reason ?? "此文件已排除，本次未读取。", []) { ContentStatus = PreviewContentStatus.NotApplicable });
        if (item.IsDirectory)
            return Task.FromResult(new PreviewResponse("", request.Offset, false, false, item.Reason ?? "文件夹不提供正文预览。", []) { ContentStatus = PreviewContentStatus.NotApplicable });
        if (item.Provider == FileHashContract.Provider) return Task.FromResult(PreviewFileHashes(item, request) with { ContentStatus = PreviewContentStatus.NotApplicable });
        return reader.PreviewAsync(item, request, ResultContentReadOptions.From(GetJob(request.JobId, cancellationToken).Request, item), cancellationToken);
    }

    private void EnsureAccepting()
    {
        if (shuttingDown)
            throw new JobStateException("程序正在退出，操作未执行。");
        if (storageFailure is not null)
            throw new IOException("结果保存不可用，请处理保存问题后重新启动。", storageFailure);
    }

    private void EnsureQueueCapacity()
    {
        if (active is not null && runs.Values.Count(run => !ReferenceEquals(run, active) && !run.Retiring) >= MaximumQueued)
            throw new JobStateException("等待任务已满，请等待或停止一个任务。");
    }

    // Only merge already-read facts here; callers may own the task-state gate.
    private JobInfo GetInfo(string id, JobInfo? durable = null) => unsavedFailures.TryGetValue(id, out var failed) ? RefreshFailedSnapshot(failed, durable) :
        (runs.TryGetValue(id, out var run) ? run.Info : durable) ?? throw new KeyNotFoundException("任务不存在。");

    private JobInfo RefreshFailedSnapshot(JobInfo failed, JobInfo? durable = null)
    {
        var confirmed = failed;
        if (runs.TryGetValue(failed.Id, out var live) && live.Info.LastSequence >= confirmed.LastSequence)
            confirmed = live.Info;
        if (durable is not null && durable.Id == failed.Id && durable.CommandId == failed.CommandId && durable.LastSequence >= confirmed.LastSequence)
            confirmed = durable;
        var refreshed = failed with
        {
            Processed = confirmed.Processed, Matches = confirmed.Matches, Issues = confirmed.Issues,
            Undetermined = confirmed.Undetermined, LastSequence = confirmed.LastSequence
        };
        unsavedFailures[failed.Id] = refreshed;
        if (live is not null) live.Info = refreshed;
        return refreshed;
    }

    private static JobInfo Copy(JobInfo job) => job with
    {
        Request = RequestSnapshot.Copy(job.Request),
        Error = job.Error?.StartsWith("结果保存失败：", StringComparison.Ordinal) == true ? SaveFailureMessage : job.Error
    };

    private static bool IsStorageFailure(Exception error) => error is IOException or UnauthorizedAccessException or SecurityException or DbException;

    private void StorageFailed(Run? run, Exception error)
    {
        storageFailure ??= error;
        // Never read storage or invoke synchronous callbacks here: every caller may own gate.
        var affected = new[] { active, run }.OfType<Run>().Distinct().Where(value => !value.CallbacksClosed).ToArray();
        foreach (var value in affected)
        {
            value.StorageFailure ??= storageFailure;
            value.Failure ??= SaveFailureMessage;
            value.Info = value.Info with { Status = JobStatus.Failed, Error = value.Failure };
            unsavedFailures[value.Info.Id] = value.Info;
        }
        foreach (var value in affected) _ = CancelResultSaving(value);
        foreach (var value in affected) _ = SignalStop(value);
        foreach (var work in rechecks) _ = work.CancelAsync();
    }

    private static Task SignalStop(Run run)
    {
        Volatile.Write(ref run.StopRequested, true);
        var task = run.CancelSource(out _);
        run.ResumeSignal.TrySetResult();
        return task;
    }

    private void RemoveQueued(Run target)
    {
        var retained = queued.Where(run => run != target).ToArray();
        queued.Clear();
        foreach (var run in retained) queued.Enqueue(run);
    }

    private void StartNext()
    {
        if (active is not null || shuttingDown || storageFailure is not null || !queued.TryDequeue(out var run))
            return;
        Volatile.Write(ref active, run);
        run.ExecutionStarted = true;
        // A durable background job must not inherit a submitting RPC's timeout or read-wait observer.
        if (ExecutionContext.IsFlowSuppressed()) _ = Task.Run(() => ExecuteAsync(run));
        else { using (ExecutionContext.SuppressFlow()) _ = Task.Run(() => ExecuteAsync(run)); }
    }

    private async Task ExecuteAsync(Run run)
    {
        IDisposable? executionScope = null;
        var resources = Channel.CreateBounded<BufferedItem<DiscoveredResource>>(new BoundedChannelOptions(256)
        {
            SingleWriter = true, SingleReader = false, FullMode = BoundedChannelFullMode.Wait
        });
        var results = Channel.CreateBounded<BufferedItem<ResultItem>>(new BoundedChannelOptions(128)
        {
            SingleWriter = false, SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });
        try
        {
            await run.Registration.Task.ConfigureAwait(false);
            run.Cancellation.Token.ThrowIfCancellationRequested();
            executionScope = execution?.Enter(run.Execution);
            await PrepareExecutionAsync(run).ConfigureAwait(false);
            run.Cancellation.Token.ThrowIfCancellationRequested();
            if (run.Info.Request.LinkedScan is not null)
            {
                resources.Writer.TryComplete();
                var linkedWriter = SaveAsync(run, results);
                try { await RunLinkedQueueAsync(run, results.Writer).ConfigureAwait(false); }
                finally { results.Writer.TryComplete(); await linkedWriter.ConfigureAwait(false); }
                return;
            }
            if (run.Info.Request.ProcessingStrategy == SearchProcessingStrategy.Deferred)
                await CollectDeferredAsync(run).ConfigureAwait(false);
            var producer = run.Info.Request.ProcessingStrategy switch
            {
                SearchProcessingStrategy.Immediate => ProduceImmediateAsync(run, resources),
                SearchProcessingStrategy.Deferred => ReplayDeferredAsync(run, resources),
                SearchProcessingStrategy.MultiPhase => ProduceAsync(run, resources),
                _ => throw new ArgumentException("检查安排无效，请重新选择。")
            };
            var workers = Enumerable.Range(0, run.Execution.ParallelFiles).Select(_ => ConsumeAsync(run, resources.Reader, results.Writer)).ToArray();
            var writer = SaveAsync(run, results);
            var producing = FinishProducingAsync();
            await Task.WhenAll(producing, writer).ConfigureAwait(false);

            async Task FinishProducingAsync()
            {
                try { await Task.WhenAll(workers.Append(producer)).ConfigureAwait(false); }
                finally { results.Writer.TryComplete(); }
            }
        }
        catch (OperationCanceledException error) when (run.Cancellation.IsCancellationRequested) { RememberDiscoveryCleanup(run, error); }
        catch (Exception error)
        {
            lock (gate) run.Failure ??= FailureMessage(error);
            _ = SignalStop(run);
        }
        finally
        {
            try { DrainBuffers(resources.Reader); DrainBuffers(results.Reader); }
            catch (Exception error) { lock (gate) run.Failure ??= FailureMessage(error); }
            await run.ObserveCallbacksAsync(run.CallbackTasks()).ConfigureAwait(false);
            await CloseCandidateSpoolAsync(run).ConfigureAwait(false);
            // Restore before StartNext; a completed task must never reset the next task's policy.
            try { executionScope?.Dispose(); }
            catch (Exception error)
            {
                lock (gate)
                {
                    run.Failure ??= FailureMessage(error);
                    if (run.StorageFailure is { } primary && !ReferenceEquals(primary, error))
                        primary.Data["ExecutionScopeRestoreFailure"] = error;
                }
            }
            Task retirement;
            lock (gate) retirement = BeginRetirement(run);
            await retirement.ConfigureAwait(false);
        }
    }

    private async Task ProduceAsync(Run run, Channel<BufferedItem<DiscoveredResource>> resources)
    {
        try
        {
            await using (var source = EnumerateSourceAsync(run, run.Cancellation.Token).GetAsyncEnumerator(run.Cancellation.Token))
            {
                while (true)
                {
                    await WaitForResumeAsync(run).ConfigureAwait(false);
                    if (!await source.MoveNextAsync().ConfigureAwait(false)) break;
                    var resource = source.Current;
                    lock (gate) run.PassCandidates = checked(run.PassCandidates + 1);
                    await WaitForResumeAsync(run).ConfigureAwait(false);
                    var lease = await run.Buffers.Candidates.AcquireAsync(BufferCharge.Discovered(resource), run.Cancellation.Token).ConfigureAwait(false);
                    var handedOff = false;
                    try
                    {
                        await resources.Writer.WriteAsync(new(resource, lease), run.Cancellation.Token).ConfigureAwait(false);
                        handedOff = true;
                        lock (gate) run.Discovered++;
                    }
                    finally { if (!handedOff) lease.Dispose(); }
                }
            }
            DiscoveryFinished(run);
        }
        catch (OperationCanceledException error) when (run.Cancellation.IsCancellationRequested) { RememberDiscoveryCleanup(run, error); }
        catch (Exception error) { Fail(run, error); }
        finally { resources.Writer.TryComplete(); }
    }

    private void RememberDiscoveryCleanup(Run run, OperationCanceledException error)
    {
        if (!LegacySnapshotCleanup.HasUnconfirmedCleanup(error)) return;
        lock (gate)
        {
            run.DiscoveryCleanupFailure ??= error;
            var message = LegacySnapshotCleanup.AddToFailureReason(run.Info.Error ?? "扫描已停止。", error);
            run.Info = run.Info with { Error = message };
        }
    }

    private async Task WaitForResumeAsync(Run run)
    {
        while (true)
        {
            Task signal;
            lock (gate)
            {
                run.Cancellation.Token.ThrowIfCancellationRequested();
                if (!run.PauseRequested)
                    return;
                signal = run.ResumeSignal.Task;
            }
            await signal.WaitAsync(run.Cancellation.Token).ConfigureAwait(false);
        }
    }

    private async Task ConsumeAsync(Run run, ChannelReader<BufferedItem<DiscoveredResource>> resources, ChannelWriter<BufferedItem<ResultItem>> results)
    {
        try
        {
            while (await resources.WaitToReadAsync(run.Cancellation.Token).ConfigureAwait(false))
            {
                await WaitForResumeAsync(run).ConfigureAwait(false);
                BufferedItem<DiscoveredResource> buffered;
                lock (gate)
                {
                    // Stop intent can precede cancellation if callback registration is busy.
                    if (Volatile.Read(ref run.StopRequested)) return;
                    run.Cancellation.Token.ThrowIfCancellationRequested();
                    if (run.PauseRequested || !resources.TryRead(out buffered)) continue;
                    run.Outstanding++;
                }
                var handedOff = false;
                ByteBudget.Lease? resultLease = null;
                try
                {
                    var resource = buffered.Value;
                    if (resource.MailBatch is not null)
                    {
                        await ConsumeScopedMailBatchAsync(run, resource, results).ConfigureAwait(false);
                        handedOff = true;
                        continue;
                    }
                    if (resource.MailCandidate)
                    {
                        await ConsumeMailAsync(run, resource, results).ConfigureAwait(false);
                        handedOff = true;
                        continue;
                    }
                    if (resource.ArchiveBatch is not null)
                    {
                        await ConsumeScopedArchiveBatchAsync(run, resource, results).ConfigureAwait(false);
                        handedOff = true;
                        continue;
                    }
                    if (resource.ArchiveCandidate)
                    {
                        var route = run.Info.Request.ExpandCompoundTar && ArchiveMemberContract.IsCompoundTarPath(resource.Path)
                            ? ArchiveMemberRoute.ExpandedCompoundTar : (ArchiveMemberRoute?)null;
                        await ConsumeArchiveAsync(run, resource, results, route).ConfigureAwait(false);
                        handedOff = true;
                        continue;
                    }
                    ResultItem item;
                    try { item = resource.MailAttachment is not null
                        ? await ReadScopedMailMemberAsync(run, resource).ConfigureAwait(false)
                        : resource.ArchiveMember is null ? await ReadOrdinaryDocumentAsync(run, resource).ConfigureAwait(false)
                        : await ReadScopedArchiveMemberAsync(run, resource).ConfigureAwait(false); }
                    catch (OperationCanceledException error) when (run.Cancellation.IsCancellationRequested)
                    {
                        item = Unknown(run, resource, ReadCoverage.NotScanned,
                            LegacySnapshotCleanup.AddToFailureReason("扫描已停止，文件尚未读完。", error));
                        if (resource.ArchiveMember is { } archive) item = BindMember(item, archive, resource.Modified);
                        if (resource.MailAttachment is { } mail) item = BindMailAttachment(item, mail);
                    }
                    catch (Exception error) when (IsFileFailure(error))
                    {
                        var stopped = run.Cancellation.IsCancellationRequested;
                        item = Unknown(run, resource, stopped ? ReadCoverage.NotScanned : ReadCoverage.Unreadable,
                            LegacySnapshotCleanup.AddToFailureReason(stopped ? "扫描已停止，文件尚未读完。" : FailureMessage(error), error));
                        if (resource.ArchiveMember is { } archive) item = BindMember(item, archive, resource.Modified);
                        if (resource.MailAttachment is { } mail) item = BindMailAttachment(item, mail);
                    }
                    // Ordinary Stop still saves the outcome of an item already taken for reading.
                    resultLease = await run.Buffers.Results.AcquireAsync(BufferCharge.Result(item), run.SavingFailed.Token).ConfigureAwait(false);
                    await results.WriteAsync(new(item, resultLease), run.SavingFailed.Token).ConfigureAwait(false);
                    resultLease = null;
                    handedOff = true;
                }
                finally
                {
                    resultLease?.Dispose();
                    buffered.Dispose();
                    if (!handedOff)
                        lock (gate) run.Outstanding--;
                }
            }
        }
        catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested) { }
        catch (Exception error) { Fail(run, error); }
    }

    private async Task<ResultItem> ReadAsync(Run run, DiscoveredResource resource, RecheckReadContext? recheck = null,
        ArchiveMemberReference? archive = null, ContentReadSession? archiveSession = null, MailAttachmentReference? mail = null,
        TextReadOptions? selectedOptions = null, ContentReadSession? linkedSession = null)
    {
        var linked = linkedSession as ILinkedContentReadSession;
        if (linkedSession is not null) LinkedScanSelectionContract.ValidateScope(run.Info.Request);
        if (linkedSession is not null && (linked is null || linked.LinkedMetadata is null || archive is not null || mail is not null ||
            archiveSession is not null || recheck is not null || selectedOptions is not null || resource.IsDirectory ||
            run.Info.Request.LinkedScan is null || resource.Path != LinkedFileSourceContract.AliasPath(linked.LinkedSource)))
            throw new ArgumentException("链接读取会话不能与普通或容器上下文混用。");
        if (resource.ArchiveCandidate || resource.ArchiveMember is not null || resource.ArchiveBatch is not null || resource.MailCandidate || resource.MailAttachment is not null || resource.MailBatch is not null) throw new InvalidOperationException("压缩包候选需要专用扫描流程。");
        if ((archive is null && mail is null) != (archiveSession is null) || archive is not null && mail is not null ||
            archive is not null && (recheck is not null || resource.IsDirectory || resource.Path != archive.ContainerPath || resource.Size != archive.UncompressedSize) ||
            mail is not null && (recheck is not null || resource.IsDirectory || resource.Path != mail.MessagePath || resource.Size != mail.DecodedSize))
            throw new ArgumentException("内部文件读取信息无效。");
        if (selectedOptions is not null && (archive is not null || mail is not null || recheck is not null))
            throw new ArgumentException("二次读取不能复用容器或延后检查上下文。");
        var id = StableId(resource.Path);
        if (resource.Excluded)
            return Unknown(run, resource, ReadCoverage.Excluded, resource.Error ?? "已按设置排除。", MatchStatus.NotMatched);
        if (resource.Error is not null)
            return Unknown(run, resource, ReadCoverage.Unreadable, resource.Error);
        run.Cancellation.Token.ThrowIfCancellationRequested();
        if (resource.IsDirectory && (run.Info.Request.RequireContentAndAnyRule ||
            (run.Info.Request.Content is not null || run.Info.Request.SelectedRules.Any(rule => !rule.NameOnly)) &&
            !run.Info.Request.SelectedRules.Any(rule => rule.NameOnly)))
            return Unknown(run, resource, ReadCoverage.Excluded, "正文条件只适用于文件，此文件夹未读取。", MatchStatus.NotMatched);
        var before = linked?.LinkedMetadata is { } fixedMetadata ? (Size: fixedMetadata.Size, Modified: fixedMetadata.ModifiedUtc) :
            archive is null && mail is null ? Metadata(resource.Path, resource.IsDirectory) : (resource.Size, resource.Modified);
        if (before.Size != resource.Size || before.Modified != resource.Modified)
            return Unknown(run, resource, ReadCoverage.Partial, "文件在等待扫描时发生变化，请重新检查。");
        if (resource.IsDirectory && run.Info.Request.SelectedRules.Any(rule => rule.NameOnly))
        {
            if (run.Matcher is not null)
            {
                var directoryContext = run.Matcher.Prepare(resource.Path, run.Cancellation.Token) with { BodyRoots = 0 };
                return NameRuleResult(run, resource, before, run.Matcher.EvaluateEmpty(directoryContext));
            }
            var eligible = run.Names.Match(resource.Path, run.Cancellation.Token);
            var directoryRules = run.RuleIds.Select((_, index) => new Search.Engine.RuleEvaluation(
                run.Names.NameOnly[index] && (eligible & (1UL << index)) != 0 ? Search.Engine.MatchDecision.Matched : Search.Engine.MatchDecision.NotMatched, 0, true)).ToArray();
            return NameRuleResult(run, resource, before, new Search.Engine.MatchEvaluation(
                CompiledRuleMatcher.Combine(directoryRules.Select(rule => rule.Decision), run.Info.Request.RuleRelation == RuleRelation.All),
                0, [], true) { Rules = directoryRules });
        }
        if ((archive is not null || mail is not null) && run.HashRules.Length != 0)
            return Unknown(run, resource, ReadCoverage.NotScanned, mail is null ? "压缩包内文件暂不支持此检查条件。" : "邮件附件暂不支持此检查条件。");
        if (run.HashRules.Length != 0) return await ReadFileHashesAsync(run, resource, before).ConfigureAwait(false);
        if (run.Matcher is null)
            return BindLinkedEarly(new ResultItem
            {
                Id = id, JobId = run.Info.Id, Path = resource.Path, Size = before.Size, Modified = before.Modified,
                CreatedUtc = resource.CreatedUtc, AccessedUtc = resource.AccessedUtc,
                IsDirectory = resource.IsDirectory, Match = MatchStatus.Matched, Coverage = ReadCoverage.Complete,
                MatchCount = 0, Provider = resource.IsDirectory ? "文件夹条件" : "文件条件"
            });

        var context = archive is not null ? run.Matcher.PrepareArchiveMember(archive, run.Cancellation.Token) :
            mail is not null ? run.Matcher.PrepareMailAttachment(mail, run.Cancellation.Token) :
            run.Matcher.Prepare(resource.Path, run.Cancellation.Token);
        if (!run.Matcher.NeedsBody(context))
            return BindLinkedEarly(NameRuleResult(run, resource, before, run.Matcher.EvaluateEmpty(context)));

        if (linkedSession is null && selectedOptions is null && archive is null && mail is null && recheck is null && IndexAcceleration is not null &&
            await TryIndexNonMatchAsync(run, resource, before).ConfigureAwait(false) is { } indexed)
            return indexed;

        using var snapshotCleanup = LegacySnapshotCleanup.Observe();
        try
        {
            var settings = run.Info.Request;
            var textOptions = linkedSession is not null ? new TextReadOptions(settings.TextEncoding, settings.TextLineEndings) : selectedOptions ?? TextReadOptions.From(settings);
            var originalSession = linkedSession ?? archiveSession ?? await reader.OpenAsync(resource.Path, textOptions, run.Cancellation.Token,
                selectedOptions is null && settings.DeferMatchCounts && !settings.IsRuleTrial, recheck?.Source, recheck?.Format ?? DeferredTextContract.Format).ConfigureAwait(false);
            await using var ownedSession = archiveSession is null && linkedSession is null ? originalSession : null;
            var session = originalSession;
            ContentReadSession? encodingRetry = null;
            ContentReadSession? asciiRetry = null;
            NavigationLayoutReader? retryLayout = null;
            NavigationLayoutReader? asciiLayout = null;
            ContentReadSession? proofRetry = null;
            NavigationLayoutReader? proofLayout = null;
            try
            {
            run.Cancellation.Token.ThrowIfCancellationRequested();
            // Bind locations to the characters consumed by the selected reading session.
            using var scanLayout = session.Provider is ("text" or "document:segments-v1") && !session.Protected
                ? new NavigationLayoutReader(session.Reader) : null;
            NavigationLayoutReader? selectedLayout = scanLayout;
            var scanRanges = scanLayout is null ? null : session.MatchRanges.ToArray();
            TextScanResult? early = null;
            AlternativeScanResult? alternativeScan = null;
            var evaluation = archive is null && mail is null && linkedSession is null && selectedOptions is null &&
                run.Info.Request.DeferMatchCounts && !run.Info.Request.IsRuleTrial &&
                session.SupportsDeferredText && session.Provider == "text" && !session.Protected
                ? (early = await EvaluateDeferredContentAsync(run.Matcher, session, context, run.Cancellation.Token, scanLayout).ConfigureAwait(false)).Evaluation
                : session.Provider == "document:segments-v1" && !session.Protected && (session.AlternativeGroups.Count != 0 || session.AlternativeGroupsConfirmed) && scanLayout is not null
                    ? (alternativeScan = await AlternativeDocumentRead.ReadForScanAsync(session, scanLayout, run.Matcher, context,
                        run.RuleIds, 16384, 250000, AllowedOccurrences(session.MatchRanges)!,
                        offset => HitLabel(session.DescribeOffset(offset)), run.Cancellation.Token).ConfigureAwait(false)).Physical
                    : await EvaluateContentAsync(run.Matcher, session, context, run.Cancellation.Token, content: scanLayout).ConfigureAwait(false);
            var observation = early?.StoppedEarly == true ? session.CaptureTextSourceObservation() : null;
            if (early?.StoppedEarly == true && observation is null)
                throw new IOException("无法保留本次读取记录，请重新检查。");
            var asciiEarlyVerified = false;
            if (early?.StoppedEarly == true && session is ITextEncodingRetry candidate && reader.SupportsAsciiOnlyObservation &&
                candidate.CanVerifyAsciiEarly(early.CharactersRead, early.StableOffset))
            {
                var verifiedObservation = await candidate.VerifyAsciiEarlyAsync(run.Cancellation.Token).ConfigureAwait(false);
                if (verifiedObservation is not null &&
                    StringComparer.Ordinal.Equals(verifiedObservation.Encoding, DeferredTextContract.AsciiOnlyObservation))
                {
                    observation = verifiedObservation;
                    asciiEarlyVerified = true;
                }
                else
                {
                    // Discard tentative results when sampled and consumed bytes cannot be reconciled.
                    proofRetry = await reader.OpenAsync(resource.Path, textOptions, run.Cancellation.Token).ConfigureAwait(false);
                    session = proofRetry;
                    proofLayout = session.Provider is ("text" or "document:segments-v1") && !session.Protected
                        ? new NavigationLayoutReader(session.Reader) : null;
                    selectedLayout = proofLayout;
                    scanRanges = proofLayout is null ? null : session.MatchRanges.ToArray();
                    evaluation = await EvaluateContentAsync(run.Matcher, session, context, run.Cancellation.Token, content: proofLayout).ConfigureAwait(false);
                    early = null; observation = null;
                }
            }
            // Other unmarked prefixes cannot establish the encoding of the unread tail.
            if (!asciiEarlyVerified && early?.StoppedEarly == true && session is ITextEncodingRetry { IsUnmarkedText: true })
            {
                var tail = new char[8192];
                while (await ((TextReader?)selectedLayout ?? session.Reader).ReadAsync(tail.AsMemory(), run.Cancellation.Token).ConfigureAwait(false) != 0) { }
            }
            if (session is ITextEncodingRetry { HasUndecodableUnmarkedText: true } failed)
            {
                encodingRetry = await failed.OpenStrictGbRetryAsync(run.Cancellation.Token).ConfigureAwait(false);
                if (encodingRetry is null)
                    return await UnconfirmedEncodingAsync().ConfigureAwait(false);
                retryLayout = encodingRetry.Provider == "text" && !encodingRetry.Protected
                    ? new NavigationLayoutReader(encodingRetry.Reader) : null;
                var retryRanges = retryLayout is null ? null : encodingRetry.MatchRanges.ToArray();
                var retryEvaluation = await EvaluateContentAsync(run.Matcher, encodingRetry, context, run.Cancellation.Token, content: retryLayout).ConfigureAwait(false);
                if (!failed.SourceStayedStable || session.SourceHash is null ||
                    !StringComparer.OrdinalIgnoreCase.Equals(session.SourceHash, encodingRetry.SourceHash))
                    return await UnconfirmedEncodingAsync().ConfigureAwait(false);
                if (TextRetryGuard.ConfirmStrictGb(session, encodingRetry))
                {
                    session = encodingRetry; evaluation = retryEvaluation;
                    selectedLayout = retryLayout; scanRanges = retryRanges;
                }
                else if (TextRetryGuard.MayReadAsciiPrefix(session, encodingRetry))
                {
                    // Both encodings failed: only the raw ASCII prefix has a shared interpretation.
                    asciiRetry = await failed.OpenAsciiPrefixRetryAsync(run.Cancellation.Token).ConfigureAwait(false);
                    if (asciiRetry is null) return await UnconfirmedEncodingAsync().ConfigureAwait(false);
                    asciiLayout = asciiRetry.Provider == "text" && !asciiRetry.Protected
                        ? new NavigationLayoutReader(asciiRetry.Reader) : null;
                    var asciiRanges = asciiLayout is null ? null : asciiRetry.MatchRanges.ToArray();
                    var asciiEvaluation = await EvaluateContentAsync(run.Matcher, asciiRetry, context, run.Cancellation.Token, content: asciiLayout).ConfigureAwait(false);
                    if (!TextRetryGuard.ConfirmAsciiPrefix(session, asciiRetry))
                        return await UnconfirmedEncodingAsync().ConfigureAwait(false);
                    session = asciiRetry; evaluation = asciiEvaluation;
                    selectedLayout = asciiLayout; scanRanges = asciiRanges;
                }
                else return await UnconfirmedEncodingAsync().ConfigureAwait(false);
                early = null; observation = null;
            }
            else if (!asciiEarlyVerified && early?.StoppedEarly == true && session is ITextEncodingRetry { IsUnmarkedText: true } verified)
            {
                if (session.Coverage != ReadCoverage.Complete || verified.CompletedEncoding is null)
                    return await UnconfirmedEncodingAsync().ConfigureAwait(false);
                observation = observation! with { Encoding = verified.CompletedEncoding };
            }
            if (observation is not null)
            {
                try { DeferredTextContract.ValidateSource(observation); }
                catch (ArgumentException error) { throw new IOException("本次读取记录无效，请重新检查。", error); }
            }
            var after = linkedSession is null && archive is null && mail is null ? Metadata(resource.Path) : before;
            var changed = before != after || originalSession.SourceChangedDuringRead || session.SourceChangedDuringRead;
            var confirmedPartialHash = alternativeScan?.ConfirmedPartialSourceHash;
            bool PartialSourceStillConfirmed() => confirmedPartialHash is null ||
                session.Coverage == ReadCoverage.Partial && session.HasCompleteExtractedSnapshot && !session.Protected &&
                !session.SourceChangedDuringRead && session.ContentStatus == PreviewContentStatus.Available &&
                session.AlternativeGroupsConfirmed && string.Equals(session.SourceHash, confirmedPartialHash, StringComparison.OrdinalIgnoreCase) &&
                alternativeScan?.ConfirmedPartialRanges is { } confirmedRanges && scanRanges is not null &&
                confirmedRanges.SequenceEqual(scanRanges) && session.MatchRanges.SequenceEqual(confirmedRanges) &&
                alternativeScan.ConfirmedPartialGroups is { } confirmedGroups && session.AlternativeGroups.SequenceEqual(confirmedGroups);
            void RequirePartialSource()
            {
                if (confirmedPartialHash is null) return;
                run.Cancellation.Token.ThrowIfCancellationRequested();
                if (!PartialSourceStillConfirmed()) throw new IOException("提取内容或文件身份无法确认，请重新检查。");
            }
            if (!PartialSourceStillConfirmed())
                changed = true;
            string? scanLayoutIdentity = null;
            if (selectedLayout is not null && !changed && !session.Protected && early?.StoppedEarly != true &&
                (session.Provider == "text" && session.Coverage is (ReadCoverage.Complete or ReadCoverage.Partial) ||
                 session.Provider == "document:segments-v1" && (session.Coverage == ReadCoverage.Partial ||
                     session.Coverage == ReadCoverage.Complete && (alternativeScan is not null || session.AlternativeGroups.Count == 0))) && session.SourceHash is { Length: 64 } &&
                session.SourceHash.All(Uri.IsHexDigit) && scanRanges is not null)
            {
                try { scanLayoutIdentity = "v1:" + selectedLayout.FinishIntrinsic(session, scanRanges, run.Cancellation.Token); }
                catch (InvalidDataException) { /* Unknown layout must not discard the existing scan result. */ }
            }
            if (scanLayoutIdentity is not null && alternativeScan is { Logical: { } logical, Page: { } grouped })
            {
                var occurrences = grouped.Locations.Select(hit => new MatchOccurrence(hit.Offset, hit.Length, hit.Word)
                {
                    RuleIndexes = hit.RuleIds.Select(rule => Array.IndexOf(run.RuleIds, rule)).ToArray()
                }).ToArray();
                if (occurrences.Any(hit => hit.RuleIndexes.Any(index => index < 0)))
                    throw new InvalidDataException("匹配规则归属无法确认。");
                evaluation = alternativeScan.Physical with
                {
                    Count = logical.Total,
                    Rules = alternativeScan.Physical.Rules.Select((rule, index) => rule with { Count = logical.Rules[index] }).ToArray(),
                    Occurrences = occurrences
                };
                scanLayoutIdentity = "v2:" + scanLayoutIdentity[3..];
            }
            var extension = Path.GetExtension(archive is not null ? ArchiveMemberLabels.From(archive).Name :
                mail is not null ? MailAttachmentContract.Describe(mail).Name : resource.Path).ToLowerInvariant();
            var incompleteLegacyCounts = run.Matcher.HasIncompleteLegacyCounts(evaluation);
            var unconfirmedAlternatives = !changed && session.Provider == "document:segments-v1" &&
                scanLayoutIdentity?.StartsWith("v2:", StringComparison.Ordinal) != true &&
                (alternativeScan is not null || extension is (".xlsx" or ".xlsm" or ".xltx" or ".xltm" or ".xls" or ".xlt" or ".ods")) &&
                (evaluation.Count > 0 || evaluation.Rules.Any(rule => rule.Count > 0));
            if (unconfirmedAlternatives)
                evaluation = AlternativeCountSafety.WithholdPositiveCounts(evaluation);
            var locations = new List<MatchLocation>();
            var evidenceCharacters = 0;
            foreach (var hit in session.Protected || changed ? [] : evaluation.Occurrences)
            {
                var description = session.DescribeOffset(hit.Offset);
                var ruleIds = hit.RuleIndexes.Select(index => run.RuleIds[index]).ToArray();
                var characters = hit.Word.Length + (description?.Length ?? 0) + ruleIds.Sum(ruleId => ruleId.Length);
                if (characters > 32768 - evidenceCharacters) continue;
                locations.Add(new(hit.Offset, hit.Length, hit.Word, description) { RuleIds = ruleIds });
                evidenceCharacters += characters;
            }
            var reason = changed ? ResultItem.ChangedDuringReadReason : observation is not null ? null : session.Protected && session.Coverage != ReadCoverage.Unreadable
                ? "受保护文件未保存原文片段，查看时需要重新解锁。" : session.Reason ??
                    (incompleteLegacyCounts ? LegacyBodyMatcher.UnavailableReason : null);
            if (!changed && observation is null && incompleteLegacyCounts &&
                reason is not null && !reason.Contains(LegacyBodyMatcher.UnavailableReason, StringComparison.Ordinal))
                reason += " " + LegacyBodyMatcher.UnavailableReason;
            if (unconfirmedAlternatives)
                reason = reason is null ? AlternativeCountSafety.UnconfirmedReason : reason + " " + AlternativeCountSafety.UnconfirmedReason;
            reason = snapshotCleanup.AddToScanReason(reason, changed, observation is not null);
            var item = new ResultItem
            {
                Id = id, JobId = run.Info.Id, Path = resource.Path, Size = before.Size, Modified = before.Modified,
                CreatedUtc = resource.CreatedUtc, AccessedUtc = resource.AccessedUtc,
                Match = changed ? MatchStatus.Undetermined : (MatchStatus)evaluation.Decision,
                Coverage = changed ? ReadCoverage.Partial : observation is not null ? ReadCoverage.Deferred : session.Coverage,
                MatchCount = evaluation.Count, CountComplete = !changed && evaluation.CountComplete,
                Reason = reason,
                FailureKind = !changed && observation is null && session.Coverage == ReadCoverage.Unreadable ? session.FailureKind : null,
                Provider = session.Provider, SourceHash = observation is not null ? null : confirmedPartialHash ?? session.SourceHash, ScanLayoutIdentity = scanLayoutIdentity, Locations = locations.ToArray(),
                DeferredSearch = !changed && observation is not null ? new(asciiEarlyVerified ? DeferredTextContract.AsciiOnlyFormat : DeferredTextContract.Format, early!.CharactersRead, early.StableOffset, observation) : null,
                Recheck = recheck is null ? null : new(recheck.Sequence, DateTimeOffset.UtcNow, changed ? RecheckSourceRelation.Changed : session.ObservedSourceChanged switch
                { true => RecheckSourceRelation.Changed, false => RecheckSourceRelation.NoObservedChange, _ => RecheckSourceRelation.Unavailable }),
                RuleResults = evaluation.Rules.Select((rule, index) => new RuleResult(run.RuleIds[index],
                    changed ? MatchStatus.Undetermined : (MatchStatus)rule.Decision, rule.Count, !changed && rule.CountComplete)).ToArray()
            };
            if (item.DeferredSearch is not null)
            {
                try { DeferredTextContract.ValidateResult(item); }
                catch (ArgumentException error) { throw new IOException("本次读取记录与文件信息不一致，请重新检查。", error); }
            }
            if (archive is not null) item = BindMember(item, archive, resource.Modified);
            if (mail is not null) item = BindMailAttachment(item, mail);
            if (changed) return PreserveNameFacts(run, item, context.NameRoots);
            item = FilterContentResult.Bind(item, session);
            item = ConverterContentResult.Bind(item, session);
            item = LinkedContentResult.Bind(item, session, run.Info.Request);
            RequirePartialSource();
            if (!run.Matcher.UsesMetadata) return item;
            var metadataEvidence = MetadataEvidence(evaluation, run, item, evidenceCharacters);
            RequirePartialSource();
            return metadataEvidence is null ? item : item with { MetadataMatches = metadataEvidence };

            async Task<ResultItem> UnconfirmedEncodingAsync()
            {
                if (linkedSession is not null) throw new IOException("链接文字编码未确认，不能回退到普通元数据路径。");
                var result = run.Matcher.UsesMetadata || run.Matcher.UsesNames
                    ? await ReadMetadataAfterFailureAsync(run, resource, before, context,
                        new FormatException("文件文字编码无法确认。"), archive, mail).ConfigureAwait(false)
                    : Unknown(run, resource, ReadCoverage.Partial, "文件文字编码无法确认，请重新检查。");
                return result with { Reason = snapshotCleanup.AddToScanReason(result.Reason, result.ChangedDuringRead, false) };
            }
            }
            finally
            {
                try
                {
                    try { asciiLayout?.Dispose(); }
                    finally
                    {
                        try { retryLayout?.Dispose(); }
                        finally { proofLayout?.Dispose(); }
                    }
                }
                finally
                {
                    try { if (asciiRetry is not null) await asciiRetry.DisposeAsync().ConfigureAwait(false); }
                    finally
                    {
                        try { if (encodingRetry is not null) await encodingRetry.DisposeAsync().ConfigureAwait(false); }
                        finally { if (proofRetry is not null) await proofRetry.DisposeAsync().ConfigureAwait(false); }
                    }
                }
            }
        }
        catch (Exception error) when (linkedSession is null && (run.Matcher.UsesMetadata || run.Matcher.UsesNames) && IsFileFailure(error) &&
            !(run.Cancellation.IsCancellationRequested && LegacySnapshotCleanup.HasUnconfirmedCleanup(error)) &&
            !(recheck?.Format == DeferredTextContract.AsciiOnlyFormat && error is NotSupportedException))
        {
            snapshotCleanup.AttachTo(error);
            try
            {
                var fallback = await ReadMetadataAfterFailureAsync(run, resource, before, context, error, archive, mail).ConfigureAwait(false);
                var reason = LegacySnapshotCleanup.AddToFailureReason(fallback.Reason ?? FailureMessage(error), error);
                return fallback with { Reason = snapshotCleanup.AddToScanReason(reason, fallback.ChangedDuringRead, false) };
            }
            catch (Exception fallbackError)
            {
                snapshotCleanup.AttachTo(fallbackError);
                LegacySnapshotCleanup.AttachPriorFailure(fallbackError, error);
                throw;
            }
        }
        catch (Exception error) { snapshotCleanup.AttachTo(error); throw; }

        ResultItem BindLinkedEarly(ResultItem item) => linkedSession is null ? item :
            LinkedContentResult.Bind(item with { Provider = "text", SourceHash = linkedSession.SourceHash }, linkedSession, run.Info.Request);
    }

    private async Task SaveAsync(Run run, Channel<BufferedItem<ResultItem>> channel)
    {
        var batch = new List<BufferedItem<ResultItem>>(CommitSize);
        var age = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                var oversized = false;
                while (batch.Count < CommitSize && channel.Reader.TryRead(out var item))
                {
                    if (batch.Count == 0) age.Restart();
                    batch.Add(item);
                    if (item.Lease.Oversized) { oversized = true; break; }
                }
                if (oversized || batch.Count == CommitSize || (batch.Count > 0 && age.ElapsedMilliseconds >= 200))
                    await FlushAsync().ConfigureAwait(false);
                if (batch.Count == 0)
                {
                    if (!await channel.Reader.WaitToReadAsync().ConfigureAwait(false)) break;
                    continue;
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(1, 200 - age.ElapsedMilliseconds)));
                try
                {
                    if (!await channel.Reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false)) break;
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { await FlushAsync().ConfigureAwait(false); }
            }
            await FlushAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            lock (gate) StorageFailed(run, error);
            channel.Writer.TryComplete(error);
            throw;
        }
        finally { ReleaseBatch(); }

        async Task FlushAsync()
        {
            if (batch.Count == 0) return;
            await writerAdmission.WaitAsync(run.SavingFailed.Token).ConfigureAwait(false);
            try
            {
                var items = batch.Where(item => !item.IsCompletionMarker).Select(item => item.Value).ToArray();
                var batchStore = items.Length == 0 ? null : store as IResultBatchCommitStore;
                var receipt = batchStore?.CommitWithFacts(run.Info.Id, items);
                var sequence = items.Length == 0 ? run.Info.LastSequence :
                    batchStore is null ? store.Commit(run.Info.Id, items) : receipt?.Sequence ?? -1;
                if (store is IArchiveRecoveryStore archiveStore)
                {
                    foreach (var proof in batch.Select(entry => entry.ArchiveProof).OfType<ArchiveRecoveryProof>())
                    {
                        receipt = archiveStore.CompleteArchiveRecovery(run.Info.Id, proof);
                        if (receipt.Sequence < sequence) throw new IOException("压缩包恢复结果的保存顺序无法确认。");
                        sequence = receipt.Sequence;
                        batchStore = store as IResultBatchCommitStore ?? throw new IOException("无法确认压缩包恢复后的保存状态。");
                    }
                }
                if (store is IMailRecoveryStore mailStore)
                {
                    foreach (var proof in batch.Select(entry => entry.MailProof).OfType<MailRecoveryProof>())
                    {
                        receipt = mailStore.CompleteMailRecovery(run.Info.Id, proof);
                        if (receipt.Sequence < sequence) throw new IOException("邮件附件恢复结果的保存顺序无法确认。");
                        sequence = receipt.Sequence;
                        batchStore = store as IResultBatchCommitStore ?? throw new IOException("无法确认邮件恢复后的保存状态。");
                    }
                }
                JobInfo next;
                var passPublished = false;
                var confirmedSequence = batchStore is null;
                try
                {
                    var persisted = (batchStore is null ? store.GetJob(run.Info.Id) : receipt?.Job)
                        ?? throw new IOException("任务保存后无法重新读取。");
                    lock (gate)
                    {
                        if (persisted.Id != run.Info.Id || persisted.CommandId != run.Info.CommandId ||
                            persisted.LastSequence < Math.Max(sequence, run.Info.LastSequence) ||
                            batchStore is not null && (sequence < 0 || sequence < run.Info.LastSequence ||
                                persisted.LastSequence != sequence || !Enum.IsDefined(persisted.Status) || persisted.Discovered < 0 ||
                                persisted.Processed < 0 || persisted.Processed < run.Info.Processed ||
                                persisted.Matches < 0 || persisted.Matches > persisted.Processed ||
                                persisted.Issues < 0 || persisted.Issues > persisted.Processed ||
                                persisted.Undetermined < 0 || persisted.Undetermined > persisted.Processed))
                            throw new IOException("任务保存后的计数无法确认。");
                        confirmedSequence = true;
                        run.Info = WithFacts(run.Info, persisted);
                        run.PassProcessed = checked(run.PassProcessed + batch.Count(item => !item.IgnorePassProgress));
                        passPublished = true;
                        run.Outstanding -= batch.Count;
                        var status = run.PauseRequested && run.Outstanding == 0 && run.Info.Status is (JobStatus.Pausing or JobStatus.Paused)
                            ? JobStatus.Paused : run.Info.Status;
                        next = run.Info with { Discovered = run.Discovered, Status = status };
                    }
                }
                catch (Exception error)
                {
                    lock (gate)
                    {
                        // Keep a confirmed commit boundary, but never advertise it with old counts as healthy progress.
                        if (confirmedSequence) run.Info = run.Info with { LastSequence = Math.Max(run.Info.LastSequence, sequence) };
                        if (!passPublished) run.PassProcessed = checked(run.PassProcessed + batch.Count(item => !item.IgnorePassProgress));
                        StorageFailed(run, error);
                    }
                    throw;
                }
                Persist(run, next);
                ReleaseBatch();
            }
            finally { writerAdmission.Release(); }
        }

        void ReleaseBatch()
        {
            foreach (var item in batch) item.Dispose();
            batch.Clear();
        }
    }

    private void Fail(Run run, Exception error)
    {
        lock (gate) run.Failure ??= FailureMessage(error);
        _ = SignalStop(run);
    }

    private static string FailureMessage(Exception error) => error switch
    {
        LegacySnapshotCleanupException => error.Message,
        LegacyEvidenceUnavailableException => "逐行或旧词表的匹配位置和次数暂时无法确认，请查看读取范围与规则。",
        CandidateSpoolPathException => "软件临时位置不可用，请检查系统临时文件夹后重试。",
        CandidateSpoolIdentityException => "软件临时文件状态无法确认，请重试。",
        InvalidExclusionPathException => "无法确认不查范围，扫描已停止。请检查不查位置后重试。",
        UnrepresentableScanPathException => "存在无法安全识别的文件名，扫描已停止。",
        UnauthorizedAccessException or SecurityException => "没有权限读取这个文件。",
        FileNotFoundException or DirectoryNotFoundException => "文件已不存在或无法访问，请重新检查。",
        FormatException => "文件内容无法读取，请检查文件是否完整。",
        TimeoutException => "读取文件超时，可稍后重查。",
        NotSupportedException => "暂不支持读取这种文件的内容。",
        IOException => "文件正在使用或无法读取，请稍后重试。",
        _ => "扫描未能完成，请重新打开软件后重试。"
    };

    private static bool IsFileFailure(Exception error) => error is IOException or UnauthorizedAccessException
        or SecurityException or NotSupportedException or FormatException or TimeoutException;

    private static (long Size, DateTimeOffset Modified) Metadata(string path, bool isDirectory = false)
    {
        if (isDirectory)
        {
            var directory = new DirectoryInfo(path);
            directory.Refresh();
            if (!directory.Exists) throw new DirectoryNotFoundException("文件夹已不存在或无法访问。");
            return (0, new DateTimeOffset(directory.LastWriteTimeUtc, TimeSpan.Zero));
        }
        var file = new FileInfo(path);
        file.Refresh();
        if (!file.Exists) throw new FileNotFoundException("文件已不存在或无法访问。", path);
        return (file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero));
    }

    private static string StableId(string path)
    {
        if (!PreviewLayoutContract.WellFormed(path)) throw new UnrepresentableScanPathException();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(System.IO.Path.GetFullPath(path))));
    }

    private static ResultItem Unknown(Run run, DiscoveredResource resource, ReadCoverage coverage, string reason,
        MatchStatus match = MatchStatus.Undetermined) => new()
    {
        Id = StableId(resource.Path), JobId = run.Info.Id, Path = resource.Path, Size = resource.Size, Modified = resource.Modified,
        CreatedUtc = resource.CreatedUtc, AccessedUtc = resource.AccessedUtc,
        IsDirectory = resource.IsDirectory,
        Provider = !resource.IsDirectory && run.HashRules.Length > 0 ? FileHashContract.Provider : null,
        Match = match, Coverage = coverage, CountComplete = false, Reason = reason,
        FailureKind = coverage == ReadCoverage.Unreadable ? resource.FailureKind : null,
        RuleResults = run.RuleIds.Select(id => new RuleResult(id, match, 0, false)).ToArray()
    };

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ResultItem NameRuleResult(Run run, DiscoveredResource resource,
        (long Size, DateTimeOffset Modified) metadata, Search.Engine.MatchEvaluation evaluation) => new()
    {
        Id = StableId(resource.Path), JobId = run.Info.Id, Path = resource.Path, Size = metadata.Size, Modified = metadata.Modified,
        CreatedUtc = resource.CreatedUtc, AccessedUtc = resource.AccessedUtc,
        IsDirectory = resource.IsDirectory, Match = (MatchStatus)evaluation.Decision, Coverage = ReadCoverage.Complete,
        CountComplete = true, Provider = RuleSet.NameOnlyProvider,
        RuleResults = evaluation.Rules.Select((rule, index) => new RuleResult(run.RuleIds[index], (MatchStatus)rule.Decision, rule.Count, rule.CountComplete)).ToArray()
    };

    private sealed record HashRule(FileHashAlgorithm[] Algorithms, HashSet<string> Values);

    private sealed partial class Run(JobInfo info, CompiledRuleMatcher? matcher, CancellationTokenSource? readCancellation = null)
    {
        public JobInfo Info = info;
        public ScanExecutionSettings Execution { get; } = ScanExecutionContract.Resolve(info.Request.Execution);
        public SemaphoreSlim? ImmediateSlots { get; } = info.Request.ProcessingStrategy == SearchProcessingStrategy.Immediate
            ? new(ScanExecutionContract.Resolve(info.Request.Execution).ParallelFiles, ScanExecutionContract.Resolve(info.Request.Execution).ParallelFiles) : null;
        public ScanBufferBudgets Buffers { get; } = new(ScanExecutionContract.Resolve(info.Request.Execution).Mode);
        public CompiledRuleMatcher? Matcher { get; } = matcher;
        public RuleNameConditions Names { get; } = matcher?.Names ?? new(info.Request);
        public string[] RuleIds { get; } = (info.Request.Content is null ? Array.Empty<string>() : [string.Empty])
            .Concat(info.Request.SelectedRules.Select(rule => rule.Id)).ToArray();
        public HashRule?[] HashRules { get; } = FileHashResolver.Conditions(info.Request).Length == 0 ? [] :
            (info.Request.Content is null ? Array.Empty<RuleCondition?>() : [info.Request.Content])
                .Concat(info.Request.SelectedRules.Select(rule => rule.NameOnly ? null : rule.Condition))
                .Select(condition => condition?.FileHash is { } hash ? new HashRule(hash.Algorithms,
                    new HashSet<string>(hash.Values, StringComparer.Ordinal)) : null).ToArray();
        public FileHashAlgorithm[] HashAlgorithms { get; } = FileHashResolver.Conditions(info.Request)
            .SelectMany(condition => condition.Algorithms).Distinct().ToArray();
        public CancellationTokenSource Cancellation { get; } = readCancellation ?? new();
        public CancellationTokenSource SavingFailed { get; } = new();
        public TaskCompletionSource Completion { get; } = NewSignal();
        public TaskCompletionSource ResumeSignal = NewSignal();
        public bool PauseRequested;
        public int Outstanding;
        public long Discovered;
        public bool UnrepresentablePaths;
        public string? Failure;
        public void Dispose() { if (readCancellation is null) Cancellation.Dispose(); SavingFailed.Dispose(); ImmediateSlots?.Dispose(); }
    }
}
























