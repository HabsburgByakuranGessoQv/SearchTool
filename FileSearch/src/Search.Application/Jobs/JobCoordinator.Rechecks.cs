using System.Runtime.ExceptionServices;
using Search.Contracts;

namespace Search.Application;

public sealed class RecheckBusyException() : Exception("正在核对其他文件，请稍后重试。");

public sealed partial class JobCoordinator
{
    private const int MaximumRechecks = 16;
    private readonly SemaphoreSlim recheckReads = new(1, 1);
    private readonly HashSet<RecheckWork> rechecks = [];
    private readonly Dictionary<string, int> recheckStops = new(StringComparer.Ordinal);
    private sealed record RecheckReadContext(long Sequence, TextSourceObservation Source, int Format);

    private static void RequireCompleteObservation(ResultItem item)
    {
        ArchiveMemberContract.RequireOrdinaryResult(item);
        if (item.DeferredSearch is not null) throw new InvalidOperationException("请先完成这个文件的内容统计。");
    }

    public Task<CompleteResultResponse> CompleteResultAsync(CompleteResultRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.JobId) || request.JobId.Length > 128 ||
            string.IsNullOrWhiteSpace(request.ItemId) || request.ItemId.Length > 128 || request.Sequence <= 0)
            throw new ArgumentException("请选择有效的检查记录。");
        cancellationToken.ThrowIfCancellationRequested();
        if (store is not IResultRecheckStore || discovery is not IFileRecheckDiscovery)
            throw new NotSupportedException("这个扫描组件暂不支持按需统计。");
        lock (gate)
        {
            EnsureAccepting();
            if (recheckStops.ContainsKey(request.JobId)) throw new InvalidOperationException("任务正在结束，请稍后重试。");
            if (rechecks.Count >= MaximumRechecks) throw new RecheckBusyException();
            NoteExitWork();
            var work = new RecheckWork(request, cancellationToken);
            rechecks.Add(work);
            // This RPC owns the work, including its real source-quota wait observer.
            work.Task = Task.Run(() => ExecuteRecheckAsync(work));
            return work.Task;
        }
    }

    private async Task<CompleteResultResponse> ExecuteRecheckAsync(RecheckWork work)
    {
        CompleteResultResponse? response = null;
        ExceptionDispatchInfo? failure = null;
        var admitted = false;
        try
        {
            var existing = ReadRecheckStore(() => ((IResultRecheckStore)store).GetRecheck(work.Request.JobId, work.Request.ItemId, work.Request.Sequence, work.Token));
            work.Token.ThrowIfCancellationRequested();
            if (existing is not null) response = ReplayRecheck(work, existing);
            else
            {
                if (!await recheckReads.WaitAsync(TimeSpan.FromSeconds(3), work.Token).ConfigureAwait(false))
                    throw new RecheckBusyException();
                admitted = true;
                response = await RecheckCoreAsync(work).ConfigureAwait(false);
            }
        }
        catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        finally
        {
            if (admitted) recheckReads.Release();
            try { await work.SealCancellationAsync().ConfigureAwait(false); }
            catch (Exception error)
            {
                if (failure is null) failure = ExceptionDispatchInfo.Capture(error);
                else failure.SourceException.Data["RecheckCancellationFailure"] = error;
            }
            lock (gate) rechecks.Remove(work);
            work.Dispose();
        }
        failure?.Throw();
        return response!;
    }

    private async Task<CompleteResultResponse> RecheckCoreAsync(RecheckWork work)
    {
        var request = work.Request;
        var recheckStore = (IResultRecheckStore)store;
        work.Token.ThrowIfCancellationRequested();
        var existing = ReadRecheckStore(() => recheckStore.GetRecheck(request.JobId, request.ItemId, request.Sequence, work.Token));
        work.Token.ThrowIfCancellationRequested();
        if (existing is not null) return ReplayRecheck(work, existing);
        var original = ReadRecheckStore(() => recheckStore.GetRecheckInput(request.JobId, request.ItemId, request.Sequence, work.Token))
            ?? throw new KeyNotFoundException("检查记录不存在。");
        ValidateRecheckInput(request, original);
        if (original.DeferredSearch is not { } deferred)
            throw new InvalidOperationException("这个文件没有需要补全的统计。");
        _ = DeferredTextContract.Copy(deferred);
        DeferredTextContract.ValidateResult(original);
        if (deferred.Format == DeferredTextContract.AsciiOnlyFormat && !reader.SupportsAsciiOnlyObservation)
            throw new NotSupportedException("这个读取组件暂不支持此检查记录，请重新扫描。");
        var job = ReadRecheckStore(() => recheckStore.GetRecheckJob(request.JobId, work.Token)) ?? throw new KeyNotFoundException("扫描记录不存在。");
        ValidateRecheckJob(request, job);
        var frozen = RequestSnapshot.Create(job.Request with { DeferMatchCounts = false }, work.Token);
        work.Token.ThrowIfCancellationRequested();
        var resource = await ((IFileRecheckDiscovery)discovery).RecheckAsync(frozen.Request,
            new(original.Id, original.Sequence, original.Path, original.IsDirectory), work.Token).ConfigureAwait(false);
        work.Token.ThrowIfCancellationRequested();
        var pathChanged = !string.Equals(resource.Path, original.Path, StringComparison.Ordinal);
        if (pathChanged) resource = new(original.Path, 0, default, "文件位置发生变化，请重新扫描。");
        var run = new Run(job with { Request = frozen.Request }, frozen.Matcher, work.Cancellation);
        ResultItem item;
        try
        {
            try { item = await ReadAsync(run, resource, new(request.Sequence, deferred.Source, deferred.Format)).ConfigureAwait(false); }
            catch (Exception error) when (IsFileFailure(error) &&
                !(deferred.Format == DeferredTextContract.AsciiOnlyFormat && error is NotSupportedException))
            { item = Unknown(run, resource, ReadCoverage.Unreadable, LegacySnapshotCleanup.AddToFailureReason(FailureMessage(error), error)); }
            if (item.Coverage == ReadCoverage.Excluded)
                item = item with { CountComplete = true, RuleResults = run.RuleIds.Select(id => new RuleResult(id, MatchStatus.NotMatched, 0, true)).ToArray() };
        }
        finally { run.Dispose(); }
        item = item with
        {
            Id = original.Id, JobId = original.JobId, Path = original.Path, IsDirectory = original.IsDirectory, Sequence = 0, DeferredSearch = null,
            Recheck = item.Recheck ?? new(request.Sequence, DateTimeOffset.UtcNow,
                pathChanged || resource.IsDirectory != original.IsDirectory || resource.Excluded || resource.Modified != default &&
                (resource.Size != original.Size || resource.Modified != original.Modified)
                    ? RecheckSourceRelation.Changed : RecheckSourceRelation.Unavailable)
        };
        DeferredTextContract.ValidateResult(item);
        work.Token.ThrowIfCancellationRequested();
        await writerAdmission.WaitAsync(work.Token).ConfigureAwait(false);
        try
        {
            lock (gate) { EnsureAccepting(); work.Token.ThrowIfCancellationRequested(); }
            var receipt = recheckStore.CommitRecheckWithFacts(request.JobId, request.ItemId, request.Sequence, item, work.Token);
            ValidateRecheckReceipt(request, original, job, receipt);
            // A committed new fact remains committed even if cancellation arrives while publishing its counters.
            var durable = receipt.Job;
            lock (gate)
                if (runs.TryGetValue(request.JobId, out var activeRun))
                {
                    if (activeRun.Info.Id != durable.Id || activeRun.Info.CommandId != durable.CommandId)
                        throw InvalidRecheckReceipt();
                    var facts = WithFacts(activeRun.Info, durable);
                    if (activeRun.Failure is null && !activeRun.StopRequested && durable.LastSequence >= facts.LastSequence &&
                        facts.Status is (JobStatus.Completed or JobStatus.CompletedWithIssues) &&
                        durable.Status is (JobStatus.Completed or JobStatus.CompletedWithIssues))
                        facts = facts with { Status = durable.Status };
                    activeRun.Info = facts;
                }
            return receipt.Result;
        }
        catch (InvalidRecheckReceiptException) { throw; }
        catch (Exception error) when (IsStorageFailure(error))
        {
            lock (gate) StorageFailed(null, error);
            throw;
        }
        finally { writerAdmission.Release(); }
    }

    private T ReadRecheckStore<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception error) when (IsStorageFailure(error)) { lock (gate) StorageFailed(null, error); throw; }
    }

    private CompleteResultResponse ReplayRecheck(RecheckWork work, ResultItem child)
    {
        var request = work.Request;
        var original = ReadRecheckStore(() => ((IResultRecheckStore)store).GetRecheckInput(request.JobId, request.ItemId, request.Sequence, work.Token))
            ?? throw InvalidRecheckReceipt();
        ValidateRecheckInput(request, original);
        var job = ReadRecheckStore(() => ((IResultRecheckStore)store).GetRecheckJob(request.JobId, work.Token))
            ?? throw InvalidRecheckReceipt();
        ValidateRecheckJob(request, job);
        if (child.Sequence > job.LastSequence) throw InvalidRecheckReceipt();
        ValidateRecheckChild(request, original, child);
        return new(request.Sequence, RecheckOutcome.AlreadyCommitted, child);
    }

    private void ValidateRecheckJob(CompleteResultRequest request, JobInfo job)
    {
        if (job.Id != request.JobId || string.IsNullOrWhiteSpace(job.CommandId) || job.Request is null ||
            job.LastSequence < request.Sequence || !Enum.IsDefined(job.Status)) throw InvalidRecheckReceipt();
        lock (gate)
            if (runs.TryGetValue(request.JobId, out var currentRun) && currentRun.Info.CommandId != job.CommandId)
                throw InvalidRecheckReceipt();
    }

    private static void ValidateRecheckInput(CompleteResultRequest request, ResultItem original)
    {
        if (original.JobId != request.JobId || original.Id != request.ItemId || original.Sequence != request.Sequence ||
            original.IsDirectory || original.DeferredSearch is null) throw InvalidRecheckReceipt();
        try { DeferredTextContract.ValidateResult(original); }
        catch (ArgumentException) { throw InvalidRecheckReceipt(); }
    }

    private static void ValidateRecheckReceipt(CompleteResultRequest request, ResultItem original, JobInfo job, RecheckCommitReceipt? receipt)
    {
        if (receipt?.Job is not { } saved || receipt.Result is not { } result || saved.Id != request.JobId ||
            saved.CommandId != job.CommandId || !Enum.IsDefined(saved.Status) || saved.LastSequence < Math.Max(request.Sequence, job.LastSequence) ||
            saved.Discovered < 0 || saved.Processed < 0 || saved.Matches < 0 || saved.Issues < 0 || saved.Undetermined < 0 ||
            result.BaseSequence != request.Sequence || !Enum.IsDefined(result.Outcome)) throw InvalidRecheckReceipt();
        if (result.Outcome == RecheckOutcome.Superseded)
        {
            if (result.Item is not null) throw InvalidRecheckReceipt();
            return;
        }
        if (result.Item is not { } child || child.Sequence > saved.LastSequence) throw InvalidRecheckReceipt();
        ValidateRecheckChild(request, original, child);
    }

    private static void ValidateRecheckChild(CompleteResultRequest request, ResultItem original, ResultItem child)
    {
        if (child.JobId != request.JobId || child.Id != request.ItemId || child.Path != original.Path ||
            child.IsDirectory != original.IsDirectory || child.Sequence <= request.Sequence || child.DeferredSearch is not null ||
            child.Recheck?.FromSequence != request.Sequence || !Enum.IsDefined(child.Match) || !Enum.IsDefined(child.Coverage) || !ContentReadFailureContract.IsValid(child) ||
            child.Coverage == ReadCoverage.Excluded && child.Match != MatchStatus.NotMatched ||
            child.MatchCount < 0 || child.Locations is null || child.RuleResults is null ||
            child.Locations.Any(location => location is null || location.Offset < 0 || location.Length < 0 || location.Word is null ||
                location.RuleIds is null || location.RuleIds.Any(id => id is null)) ||
            child.RuleResults.Any(rule => rule is null || rule.RuleId is null || !Enum.IsDefined(rule.Match) || rule.MatchCount < 0) ||
            child.SourceHash is { } hash && (hash.Length != 64 || !hash.All(Uri.IsHexDigit))) throw InvalidRecheckReceipt();
        try { DeferredTextContract.ValidateResult(child); }
        catch (ArgumentException) { throw InvalidRecheckReceipt(); }
    }

    private static InvalidRecheckReceiptException InvalidRecheckReceipt() => new();
    private sealed class InvalidRecheckReceiptException() : IOException("检查结果无法确认，原记录已保留，请重新选择。");

    public Task<JobInfo> StopAsync(string jobId) => StopWithIdentityAsync(jobId, null);

    public Task<JobInfo> StopVerifiedAsync(VerifiedJobCommand command)
    {
        ValidateVerifiedControl(command);
        return StopWithIdentityAsync(command.JobId, command.Started);
    }

    private async Task<JobInfo> StopWithIdentityAsync(string jobId, DateTimeOffset? expectedStarted)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        using var control = EnterExternalControl();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        JobInfo? observed;
        try { observed = expectedStarted is null ? null : GetJob(jobId, deadline.Token); }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        { throw new TimeoutException("任务身份尚未确认，请稍后重试停止。", error); }
        if (expectedStarted is { } initialStart && observed!.Started != initialStart)
            throw new JobStateException("任务开始身份已变化，本次未提交停止。");
        var stopping = BeginRecheckStop(jobId, expectedStarted, observed);
        var retirement = Task.WhenAll(stopping.Select(ObserveRecheckExitAsync));
        JobInfo? response = null;
        ExceptionDispatchInfo? failure = null;
        try { response = await StopCoreAsync(jobId, deadline, expectedStarted).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        { failure = ExceptionDispatchInfo.Capture(new TimeoutException("任务尚未结束，请稍后重试停止。", error)); }
        catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        try
        {
            await retirement.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            var cleanup = error is OperationCanceledException && deadline.IsCancellationRequested
                ? new TimeoutException("文件核对尚未结束，请稍后重试停止。", error) : error;
            if (failure is null) failure = ExceptionDispatchInfo.Capture(cleanup);
            else if (!ReferenceEquals(failure.SourceException, cleanup)) failure.SourceException.Data["RecheckCleanupFailure"] = cleanup;
        }
        finally
        {
            if (retirement.IsCompleted) EndRecheckStop(jobId);
            else _ = ReleaseRecheckStopWhenRetiredAsync(jobId, retirement);
        }
        failure?.Throw();
        try
        {
            var result = stopping.Length == 0 ? response! : GetJob(jobId, deadline.Token);
            if (expectedStarted is { } finalStart && result.Started != finalStart)
                throw new JobStateException("任务开始身份已变化，停止结果无法确认。");
            return result;
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        { throw new TimeoutException("任务尚未结束，请稍后重试停止。", error); }
    }

    private RecheckWork[] BeginRecheckStop(string jobId, DateTimeOffset? expectedStarted, JobInfo? observed)
    {
        RecheckWork[] stopping;
        lock (gate)
        {
            if (expectedStarted is { } expected &&
                (runs.TryGetValue(jobId, out var existing) ? existing.Info.Started != expected : observed?.Started != expected))
                throw new JobStateException("任务开始身份已变化，本次未提交停止。");
            if (recoveryPreparations.TryGetValue(jobId, out var preparation)) preparation.Stopped = true;
            recheckStops.TryGetValue(jobId, out var count);
            recheckStops[jobId] = count + 1;
            stopping = rechecks.Where(work => work.Request.JobId == jobId).ToArray();
        }
        foreach (var work in stopping) _ = work.CancelAsync();
        return stopping;
    }

    private void EndRecheckStop(string jobId)
    {
        lock (gate)
        {
            if (recheckStops[jobId] == 1) recheckStops.Remove(jobId);
            else recheckStops[jobId]--;
        }
    }

    private async Task ReleaseRecheckStopWhenRetiredAsync(string jobId, Task retirement)
    {
        try { await retirement.ConfigureAwait(false); }
        catch { /* Stop already reported that the operation did not retire in time. */ }
        finally { EndRecheckStop(jobId); }
    }

    private static async Task ObserveRecheckExitAsync(RecheckWork work)
    {
        try { await work.Task.ConfigureAwait(false); }
        catch (OperationCanceledException error) when (work.Token.IsCancellationRequested)
        {
            if (error.Data["RecheckCancellationFailure"] is Exception callbackFailure)
                ExceptionDispatchInfo.Capture(callbackFailure).Throw();
        }
    }

    private sealed class RecheckWork : IDisposable
    {
        private readonly object sync = new();
        private readonly CancellationTokenRegistration parent;
        private Task? cancellation;
        private bool disposed, closing;
        internal CompleteResultRequest Request { get; }
        internal CancellationTokenSource Cancellation { get; } = new();
        internal CancellationToken Token { get; }
        internal Task<CompleteResultResponse> Task { get; set; } = null!;
        internal RecheckWork(CompleteResultRequest request, CancellationToken token)
        {
            Request = request;
            Token = Cancellation.Token;
            parent = token.UnsafeRegister(static state => { _ = ((RecheckWork)state!).CancelAsync(); }, this);
        }
        internal Task CancelAsync()
        {
            lock (sync) return disposed || closing ? System.Threading.Tasks.Task.CompletedTask : cancellation ??= Cancellation.CancelAsync();
        }
        internal Task SealCancellationAsync()
        {
            parent.Dispose();
            lock (sync) { closing = true; return cancellation ?? System.Threading.Tasks.Task.CompletedTask; }
        }
        public void Dispose()
        {
            parent.Dispose();
            lock (sync) { disposed = true; Cancellation.Dispose(); }
        }
    }
}

