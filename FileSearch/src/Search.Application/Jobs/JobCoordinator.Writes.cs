using System.Runtime.ExceptionServices;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    // Never wait for storage while holding gate. Recovery owns this slot before any producer starts.
    private readonly SemaphoreSlim writerAdmission = new(1, 1);
    private Guid ruleRevision = Guid.NewGuid();
    private const string WriterBusyMessage = "任务正在准备，请稍后重试。";

    private void EnterShortWrite(CancellationToken cancellationToken = default)
    {
        do
        {
            lock (gate)
                if (active?.NeedsRecovery == true) throw new InvalidOperationException(WriterBusyMessage);
        }
        while (!writerAdmission.Wait(25, cancellationToken));
        lock (gate)
        {
            if (active?.NeedsRecovery != true) return;
            writerAdmission.Release();
            throw new InvalidOperationException(WriterBusyMessage);
        }
    }

    public void SaveRules(IReadOnlyList<RuleSet> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        using var control = EnterExternalControl();
        EnterShortWrite();
        try
        {
            lock (gate) EnsureAccepting();
            SaveRulesWithRevision(rules);
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            lock (gate) StorageFailed(null, error);
            throw;
        }
        finally { writerAdmission.Release(); }
    }

    public RuleSnapshot GetRuleSnapshot()
    {
        using var control = EnterExternalControl();
        writerAdmission.Wait();
        try
        {
            lock (gate) EnsureAccepting();
            var rules = store.GetRules();
            return new(rules, RuleSaveContract.Token(ruleRevision, rules));
        }
        finally { writerAdmission.Release(); }
    }

    public RuleSaveResponse SaveRulesIfUnchanged(string expectedToken, RuleSet[] rules, bool supportsTextSources = true,
        bool supportsLegacyRowCounting = true, bool supportsFileListSources = false, bool supportsLegacyPerLine = false)
    {
        RuleSaveContract.ValidateHash(expectedToken);
        ArgumentNullException.ThrowIfNull(rules);
        using var control = EnterExternalControl();
        EnterShortWrite();
        try
        {
            lock (gate) EnsureAccepting();
            var current = store.GetRules();
            var token = RuleSaveContract.Token(ruleRevision, current);
            if (token != expectedToken)
                return new(false, current, token);
            RuleSaveContract.ValidateLegacyRowsSupport(current, rules, supportsLegacyRowCounting);
            RuleSaveContract.ValidateLegacyPerLineSupport(current, rules, supportsLegacyPerLine);
            ReferenceFileListSourceContract.ValidateSaveSupport(current, rules, supportsFileListSources);
            if (!supportsTextSources)
            {
                rules = PreserveLegacyRuleText(current, rules);
                RuleSaveContract.ValidateSize(rules);
            }
            SaveRulesWithRevision(rules);
            current = store.GetRules();
            return new(true, current, RuleSaveContract.Token(ruleRevision, current));
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            lock (gate) StorageFailed(null, error);
            throw;
        }
        finally { writerAdmission.Release(); }
    }

    // Caller owns writerAdmission; only this exception guarantees no durable change.
    private void SaveRulesWithRevision(IReadOnlyList<RuleSet> rules)
    {
        var previous = ruleRevision;
        ruleRevision = Guid.NewGuid();
        try { store.SaveRules(rules); }
        catch (RuleTextPreservationException) { ruleRevision = previous; throw; }
    }

    private static RuleSet[] PreserveLegacyRuleText(RuleSet[] current, RuleSet[] requested)
    {
        var sources = current.Where(rule => rule.NameTextSource is not null || rule.BodyTextSource is not null)
            .ToDictionary(rule => rule.Id, StringComparer.Ordinal);
        if (sources.Count == 0) return requested;
        var preserved = new RuleSet[requested.Length];
        for (var index = 0; index < requested.Length; index++)
        {
            var rule = requested[index].ForExecution();
            if (sources.Remove(rule.Id, out var previous))
            {
                rule = RuleTextSource.RetainMatching(rule, previous);
                if (rule.NameTextSource != previous.NameTextSource || rule.BodyTextSource != previous.BodyTextSource)
                    throw RequiresTextSupport();
            }
            preserved[index] = rule;
        }
        if (sources.Count != 0) throw RequiresTextSupport();
        return preserved;
    }

    private static ArgumentException RequiresTextSupport() => new("此规则集含有保留的词表原文，请用支持原文的版本修改或删除它。");

    private static JobInfo WithFacts(JobInfo current, JobInfo durable) =>
        current.Id == durable.Id && current.CommandId == durable.CommandId && durable.LastSequence >= current.LastSequence
            ? current with
            {
                Processed = durable.Processed, Matches = durable.Matches, Issues = durable.Issues,
                Undetermined = durable.Undetermined, LastSequence = durable.LastSequence
            } : current;

    private JobInfo AwaitResumeRegistration(Run run)
    {
        run.Registration.Task.GetAwaiter().GetResult();
        run.RegistrationFailure?.Throw();
        lock (gate) return Copy(run.Info);
    }

    // Caller owns writerAdmission; memory intent can still change while the durable write completes.
    private void Persist(Run run, JobInfo info)
    {
        lock (gate)
        {
            info = WithFacts(info, run.Info);
            if (run.Failure is not null) info = info with { Status = JobStatus.Failed, Error = run.Failure };
            else if (run.StopRequested && info.Status is not (JobStatus.Stopped or JobStatus.Failed))
                info = info with { Status = JobStatus.Stopping };
            if (info.Status is not (JobStatus.Stopped or JobStatus.Completed or JobStatus.CompletedWithIssues or JobStatus.Failed))
                info = info with { Finished = null };
        }
        try { store.UpdateJob(info); }
        catch (Exception error)
        {
            lock (gate) StorageFailed(run, error);
            throw;
        }
        lock (gate)
        {
            var current = WithFacts(run.Info, info) with { Discovered = Math.Max(run.Info.Discovered, info.Discovered) };
            // A successful older write cannot undo stop/failure intent that arrived while it was in storage.
            if (run.Failure is not null && (info.Status != JobStatus.Failed || info.Error != run.Failure))
                run.Info = current.Status == JobStatus.Failed ? current : current with { Status = JobStatus.Stopping };
            else if (run.StopRequested && info.Status is not (JobStatus.Stopped or JobStatus.Failed))
                run.Info = current with { Status = JobStatus.Stopping };
            else run.Info = current with { Status = info.Status, Finished = info.Finished, Error = info.Error };
        }
    }

    private async Task PrepareExecutionAsync(Run run)
    {
        await writerAdmission.WaitAsync(run.Cancellation.Token).ConfigureAwait(false);
        try
        {
            run.Cancellation.Token.ThrowIfCancellationRequested();
            if (run.NeedsRecovery)
            {
                try { store.PrepareRecovery(run.Info.Id, run.Cancellation.Token); }
                catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    lock (gate) StorageFailed(run, error);
                    throw;
                }
                JobInfo prepared;
                try
                {
                    prepared = store.GetJob(run.Info.Id) ?? throw new IOException("任务恢复后无法重新读取。");
                    if (prepared.Id != run.Info.Id || prepared.CommandId != run.Info.CommandId || prepared.LastSequence < run.Info.LastSequence)
                        throw new IOException("任务恢复后返回了不一致的保存状态。");
                }
                catch (Exception error)
                {
                    lock (gate) StorageFailed(run, error);
                    throw;
                }
                lock (gate)
                {
                    run.Info = WithFacts(run.Info, prepared);
                    run.Discovered = prepared.Discovered;
                    run.NeedsRecovery = false;
                }
            }
            run.Cancellation.Token.ThrowIfCancellationRequested();
            JobInfo running;
            lock (gate)
            {
                run.Cancellation.Token.ThrowIfCancellationRequested();
                running = run.Info with { Status = JobStatus.Running };
            }
            Persist(run, running);
        }
        finally { writerAdmission.Release(); }
    }

    private sealed partial class Run
    {
        public Exception? DiscoveryCleanupFailure;
        public TaskCompletionSource Registration { get; } = NewSignal();
        public bool NeedsRecovery;
        public bool IsRecoveryRun;
        public bool StopRequested;
        public bool RegistrationSaved;
        public bool RegistrationWriteFailed;
        public ExceptionDispatchInfo? RegistrationFailure;
    }
}
