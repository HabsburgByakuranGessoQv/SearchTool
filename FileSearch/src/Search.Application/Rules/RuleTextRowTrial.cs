using Search.Contracts;
using Search.Engine;

namespace Search.Application;

/// <summary>Explains one word-list row and evaluates complete, in-memory examples with the scan matchers.</summary>
public static class RuleTextRowTrial
{
    public static async Task<RuleTextRowTrialResult> EvaluateAsync(RuleSet rule, RuleTextRowTrialRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Document is null || rule.Condition is null)
            throw new ArgumentException("试用的词表或规则条件不完整。");
        token.ThrowIfCancellationRequested();
        var kind = request.Document.Kind;
        if (!Enum.IsDefined(request.TextLineEndings) || kind == WordListKind.Name && request.TextLineEndings != TextLineEndingMode.All)
            throw new ArgumentException("试用的文字换行方式无效。");
        var source = kind switch
        {
            WordListKind.Name => rule.NameTextSource,
            WordListKind.Content => rule.BodyTextSource,
            _ => null
        } ?? throw new ArgumentException("当前条件缺少可试用的词表原文。");
        if (request.NormalizeQuotes is { } quotes) source = source with { NormalizeQuotes = quotes };
        source = RuleTextImport.ApplyLegacyLineLengthOption(kind, source, request.ChangeLegacyLineLength, request.LegacyLineLength);
        source = RuleTextImport.ApplyLegacyLikeOption(kind, source, request.ChangeLegacyLikeProfile, request.LegacyLikeProfile);
        source = RuleTextImport.ApplyLegacyNearOption(kind, source, request.ChangeLegacyDefaultNearGap, request.LegacyDefaultNearGap);
        if (request.Expression is not { Length: >= 1 and <= 4096 } expression || expression.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
            !PreviewLayoutContract.WellFormed(expression)) throw new ArgumentException("请输入一条有效的词表条件。");
        var nameSample = kind == WordListKind.Name;
        if (request.Samples is not { Length: <= 2 } || request.Samples.Any(sample => sample is null ||
            !Valid(sample.Text, nameSample ? RuleTextRowSample.MaximumLocation : RuleTextRowSample.MaximumText, singleLine: nameSample) ||
            !Valid(sample.FileName, RuleTextRowSample.MaximumLocation, singleLine: true) ||
            !Valid(sample.Folder, RuleTextRowSample.MaximumLocation, singleLine: true)))
            throw new ArgumentException("试用样本过长或包含无效文字。");
        if (source.NormalizeQuotes) expression = ReferenceBooleanExpression.NormalizeReferenceQuotes(expression);

        var name = kind == WordListKind.Name ? ReferenceBooleanNameExpression.Convert(expression, source.Wildcards) : null;
        var body = kind == WordListKind.Content ? WithScope(ReferenceBooleanExpression.Convert(expression, source.Wildcards,
            source.RegexOperands, source.ReferenceCase, source.LegacyLineLength, source.LegacyDefaultNearGap, source.LegacyLikeProfile)) : null;
        token.ThrowIfCancellationRequested();
        if (request.Samples.Length == 0) return new(kind, name, body, []);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var results = new MatchStatus[request.Samples.Length];
        try
        {
            var fullPath = rule.NameScope == FileNameScope.FullPath;
            var nameMatcher = name is null ? null : NameConditions.Compile(name, rule.NameMatchCase, fullPath);
            var bodyMatcher = body is null ? null : CompiledCondition.CompileMany([new(RuleTemplates.ToEngine(body), rule.MatchCase,
                (Search.Engine.MatchSource)(int)MetadataMatchContract.Sources(body))], requireAll: false, LineEvidenceScratch.Open, deadline.Token,
                allowExpandedLegacy: true);
            for (var index = 0; index < request.Samples.Length; index++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var sample = request.Samples[index];
                if (nameMatcher is not null)
                {
                    var target = fullPath ? sample.Text.Replace('/', Path.DirectorySeparatorChar) : sample.Text;
                    var fileName = fullPath ? Path.GetFileName(Path.TrimEndingDirectorySeparator(target)) : target;
                    results[index] = nameMatcher.IsMatch(target, fileName, deadline.Token) ? MatchStatus.Matched : MatchStatus.NotMatched;
                }
                else
                {
                    using var reader = new StringReader(sample.Text);
                    var evaluated = await bodyMatcher!.EvaluateAsync(reader, maxEvidence: 0, cancellationToken: deadline.Token,
                        metadata: new(sample.FileName, sample.Folder),
                        lineBreaks: new TextReadOptions(TextFileEncoding.Automatic, request.TextLineEndings).LineBreaks).ConfigureAwait(false);
                    results[index] = evaluated.Decision switch
                    {
                        MatchDecision.Matched => MatchStatus.Matched,
                        MatchDecision.NotMatched => MatchStatus.NotMatched,
                        _ => MatchStatus.Undetermined
                    };
                }
            }
            deadline.Token.ThrowIfCancellationRequested();
            return new(kind, name, body, results);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            return new(kind, name, body, [], TimedOut: true);
        }

        RuleCondition WithScope(RuleCondition condition) => condition with
        {
            IncludeFileName = condition.Type is not (ConditionType.Near or ConditionType.LineRange or ConditionType.VisualPattern) && rule.Condition.IncludeFileName,
            IncludeFolderPath = condition.Type is not (ConditionType.Near or ConditionType.LineRange or ConditionType.VisualPattern) && rule.Condition.IncludeFolderPath,
            BodyLines = rule.Condition.BodyLines,
            BodyLineByLine = rule.Condition.BodyLineByLine
        };
    }

    private static bool Valid(string text, int maximum, bool singleLine = false) => text is not null && text.Length <= maximum &&
        !text.Contains('\0') && (!singleLine || text.IndexOfAny(['\r', '\n']) < 0) && PreviewLayoutContract.WellFormed(text);
}
