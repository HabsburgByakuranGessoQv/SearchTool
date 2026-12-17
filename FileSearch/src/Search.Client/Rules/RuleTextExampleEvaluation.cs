using Search.Contracts;

namespace Search.Client;

public sealed record RuleTextExampleOutcome(string Name, bool ExpectedMatch, MatchStatus? Actual, bool? MeetsExpectation, string? Reason);
public sealed record RuleTextExampleReport(RuleTextExampleOutcome[] Outcomes)
{
    public bool Complete => Outcomes.Length > 0 && Outcomes.All(item => item.MeetsExpectation is not null);
    public bool AllPassed => Complete && Outcomes.All(item => item.MeetsExpectation == true);
}

// An optional consumer of the existing two-sample evaluator. It does not broaden
// the matcher contract, write rules or persist an old verdict as current truth.
public static class RuleTextExampleEvaluation
{
    public static async Task<RuleTextExampleReport> RunAsync(RuleTextExampleSet value, string expression,
        WordListKind kind, string interpretationKey,
        Func<string, RuleTextRowSample[], CancellationToken, Task<RuleTextRowTrialResult>> evaluate,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(evaluate);
        token.ThrowIfCancellationRequested();
        var examples = RuleTextExampleFile.Copy(value);
        RuleTextExampleFile.RequireSameInterpretation(examples, expression, kind, interpretationKey, examples.TextLineEndings);
        var outcomes = examples.Examples.Select(item => new RuleTextExampleOutcome(item.Name, item.ExpectedMatch, null, null, "尚未核对。")).ToArray();
        string? conditionIdentity = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        for (var offset = 0; offset < examples.Examples.Length; offset += 2)
        {
            token.ThrowIfCancellationRequested();
            var samples = examples.Examples.Skip(offset).Take(2).Select(item => item.Sample with { }).ToArray();
            RuleTextRowTrialResult result;
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                // Cancellation requests stop but never detach this admitted work.
                // The owner must wait until the callback actually settles.
                result = await evaluate(expression, samples, deadline.Token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                deadline.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                Pending(offset, "集合核对已到时间限制，未确认结果。");
                token.ThrowIfCancellationRequested();
                return new(outcomes);
            }
            if (result is null || result.Kind != kind || (result.Name is not null) != (kind == WordListKind.Name) ||
                (result.Body is not null) != (kind == WordListKind.Content) || result.Results is null ||
                result.Results.Length != (result.TimedOut ? 0 : samples.Length) ||
                result.Results.Any(item => !Enum.IsDefined(item)))
                throw new InvalidDataException("正反例核对回复与当前批次不一致，未采纳结果。");
            var identity = kind == WordListKind.Name
                ? System.Text.Json.JsonSerializer.Serialize(result.Name, Protocol.Json)
                : System.Text.Json.JsonSerializer.Serialize(result.Body, Protocol.Json);
            if (conditionIdentity is not null && !string.Equals(conditionIdentity, identity, StringComparison.Ordinal))
                throw new InvalidDataException("各批试用的条件或范围不一致，未采纳本次核对结果。");
            conditionIdentity = identity;
            if (result.TimedOut)
            {
                Pending(offset, "本批核对超时，停止后续批次；超时不当作不匹配。");
                token.ThrowIfCancellationRequested();
                return new(outcomes);
            }
            for (var index = 0; index < samples.Length; index++)
            {
                var expected = examples.Examples[offset + index]; var actual = result.Results[index];
                var confirmed = actual is MatchStatus.Matched or MatchStatus.NotMatched;
                outcomes[offset + index] = new(expected.Name, expected.ExpectedMatch, actual,
                    confirmed ? (actual == MatchStatus.Matched) == expected.ExpectedMatch : null,
                    confirmed ? null : "匹配器无法确认，不当作通过或不匹配。");
            }
        }
        token.ThrowIfCancellationRequested();
        return new(outcomes);

        void Pending(int first, string reason)
        {
            for (var index = first; index < outcomes.Length; index++)
                outcomes[index] = outcomes[index] with { Reason = reason };
        }
    }
}
