using Search.Client;

namespace Search.Cli;

internal enum CliExampleTargetState { Pending, Running, Passed, Mismatched, Undetermined, Failed, Cancelled }
internal sealed record CliExampleTargetStatus(int Index, string RuleId, int Samples, CliExampleTargetState State);

// The complete target list is fixed before execution. Missing targets never
// disappear from the denominator or turn an interrupted batch into a pass.
internal sealed class CliExampleSuiteLedger
{
    private readonly CliExampleTargetStatus[] targets;
    internal CliExampleSuiteLedger((string RuleId, int Samples)[] entries)
    {
        if (entries is not { Length: >= 1 and <= CliRuleExampleSuite.MaximumFiles } ||
            entries.Any(item => string.IsNullOrWhiteSpace(item.RuleId) || item.Samples is < 1 or > RuleTextExampleFile.MaximumExamples) ||
            entries.Sum(item => item.Samples) > 2048) throw new ArgumentException("批次目标清单无效。");
        targets = entries.Select((item, index) => new CliExampleTargetStatus(index, item.RuleId, item.Samples, CliExampleTargetState.Pending)).ToArray();
    }
    internal bool Complete => targets.All(item => item.State is CliExampleTargetState.Passed or CliExampleTargetState.Mismatched);
    internal bool AllPassed => targets.All(item => item.State == CliExampleTargetState.Passed);
    internal int Finished => targets.Count(item => item.State is CliExampleTargetState.Passed or CliExampleTargetState.Mismatched or CliExampleTargetState.Undetermined);
    internal CliExampleTargetStatus[] Snapshot() => targets.ToArray();
    internal void Begin(int index)
    {
        if ((uint)index >= targets.Length || targets[index].State != CliExampleTargetState.Pending || targets.Any(item => item.State == CliExampleTargetState.Running))
            throw new InvalidOperationException("批次目标状态无法确认。");
        targets[index] = targets[index] with { State = CliExampleTargetState.Running };
    }
    internal void Finish(int index, RuleTextExampleReport report)
    {
        if ((uint)index >= targets.Length || targets[index].State != CliExampleTargetState.Running ||
            report is null || report.Outcomes is null || report.Outcomes.Length != targets[index].Samples)
            throw new InvalidDataException("批次目标回应样本数不一致。");
        targets[index] = targets[index] with { State = report.AllPassed ? CliExampleTargetState.Passed :
            report.Complete ? CliExampleTargetState.Mismatched : CliExampleTargetState.Undetermined };
    }
    internal void Interrupt(bool cancelled)
    {
        for (var index = 0; index < targets.Length; index++)
            if (targets[index].State == CliExampleTargetState.Running)
                targets[index] = targets[index] with { State = cancelled ? CliExampleTargetState.Cancelled : CliExampleTargetState.Failed };
    }
    internal object Summary() => new { targets = Snapshot(), rules = targets.GroupBy(item => item.RuleId, StringComparer.Ordinal)
        .Select(group => new { ruleId = group.Key, targets = group.Select(item => item.Index).ToArray(),
            complete = group.All(item => item.State is CliExampleTargetState.Passed or CliExampleTargetState.Mismatched),
            allPassed = group.All(item => item.State == CliExampleTargetState.Passed) }).ToArray() };
}
