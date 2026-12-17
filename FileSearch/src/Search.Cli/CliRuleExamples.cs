using Search.Client;
using Search.Contracts;

namespace Search.Cli;

internal static class CliRuleExamples
{
    internal static CliCommand Parse(string[] args)
    {
        var data = CliCommand.DefaultDataDirectory; string? file = null, rule = null, suite = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 1; index < args.Length; index++)
        {
            var name = args[index];
            if (!seen.Add(name) || ++index >= args.Length) throw Invalid();
            var value = args[index];
            switch (name)
            {
                case "--data": data = LocalEndpoint.ValidateDataDirectory(value); break;
                case "--request": file = LocalEndpoint.ValidateDataDirectory(value); break;
                case "--suite": suite = LocalEndpoint.ValidateDataDirectory(value); break;
                case "--rule": StartControlContract.ValidateKey(value); rule = value; break;
                default: throw Invalid();
            }
        }
        if (suite is not null)
        {
            if (file is not null || rule is not null) throw Invalid();
            return new("example-suite", data, null, null, null, 0, 0, ResultView.All, suite);
        }
        if (file is null || rule is null) throw Invalid();
        return new("examples", data, rule, null, null, 0, 0, ResultView.All, file);
    }

    internal static async Task<int> RunAsync(SearchClient client, CliCommand command, Action<object> write, CancellationToken token)
    {
        var bytes = await CliLocalInput.ReadAsync(command.InputFile!, RuleTextExampleFile.MaximumBytes, token).ConfigureAwait(false);
        var examples = RuleTextExampleFile.Decode(bytes);
        var snapshot = await client.CallAsync<RuleSnapshot>("ruleSnapshot", new { }, token).ConfigureAwait(false);
        var (document, key) = Bind(snapshot, command.Id!, examples);
        write(new { kind = "example-check-start", ruleId = command.Id, examples.Expression, examples.Kind,
            interpretationKey = key, count = examples.Examples.Length });
        var report = await RuleTextExampleEvaluation.RunAsync(examples, examples.Expression, examples.Kind, key,
            (expression, samples, cancellation) => client.TrialRuleTextRowAsync(new(document, expression, samples)
                { TextLineEndings = examples.TextLineEndings }, cancellation), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        foreach (var outcome in report.Outcomes) write(new { kind = "example-outcome", outcome });
        write(new { kind = "example-check-end", ruleId = command.Id, count = report.Outcomes.Length,
            complete = report.Complete, allPassed = report.AllPassed, wholeTableCountingVerified = false });
        return report.AllPassed ? 0 : 3;
    }

    internal static (RuleTextEditorRequest Document, string Key) Bind(RuleSnapshot snapshot, string ruleId, RuleTextExampleSet examples)
    {
        if (snapshot is null || snapshot.Rules is null) throw new InvalidDataException("规则快照无法确认。");
        try { RuleSaveContract.ValidateHash(snapshot.Token); }
        catch (ArgumentException error) { throw new InvalidDataException("规则快照令牌无法确认。", error); }
        var matching = snapshot.Rules.Where(rule => rule is not null && rule.Id == ruleId).ToArray();
        if (matching.Length != 1) throw new ArgumentException("指定规则不存在或身份不唯一，未核对样本。");
        var rule = matching[0];
        if ((examples.Kind == WordListKind.Name ? rule.NameTextSource : rule.BodyTextSource) is null)
            throw new ArgumentException("指定规则没有此类保真词表，未用其他规则代替。");
        var key = RuleTextExampleFile.InterpretationKey(rule, false, null, examples.TextLineEndings);
        RuleTextExampleFile.RequireSameInterpretation(examples, examples.Expression, examples.Kind, key, examples.TextLineEndings);
        return (new(ruleId, snapshot.Token, examples.Kind), key);
    }
    internal static object DescribeInterpretation(RuleSet rule, WordListKind kind, TextLineEndingMode lineEndings = TextLineEndingMode.All)
    {
        var source = (kind == WordListKind.Name ? rule.NameTextSource : rule.BodyTextSource)
            ?? throw new ArgumentException("词表解释来源缺失。");
        return new { kind, textLineEndings = lineEndings, matchCase = kind == WordListKind.Name ? rule.NameMatchCase : rule.MatchCase,
            nameScope = kind == WordListKind.Name ? rule.NameScope.ToString() : null,
            includeFileName = kind == WordListKind.Content && rule.Condition.IncludeFileName,
            includeFolderPath = kind == WordListKind.Content && rule.Condition.IncludeFolderPath,
            bodyLines = kind == WordListKind.Content ? rule.Condition.BodyLines : null,
            bodyLineByLine = kind == WordListKind.Content && rule.Condition.BodyLineByLine,
            source.Encoding, source.Wildcards, source.RequireAll, source.NormalizeQuotes, source.RegexOperands,
            source.ReferenceCase, source.LegacyLineLength, source.LegacyDefaultNearGap, source.LegacyLikeProfile,
            source.CountMatchedRows, editorLikeOverride = false };
    }
    private static ArgumentException Invalid() => new("examples须使用--rule与--request，或单独--suite；不支持临时修改规则或解释选项。");
}
