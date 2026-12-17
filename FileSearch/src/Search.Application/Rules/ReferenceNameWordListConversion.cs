using Search.Contracts;

namespace Search.Application;

/// <summary>Prepares a complete name-condition conversion without changing its source.</summary>
public static class ReferenceNameWordListConverter
{
    public static Task<ReferenceNameWordListConversion> PreviewAsync(IWordListReader reader, WordListReference reference,
        bool wildcards, bool requireAll, CancellationToken cancellationToken = default) =>
        PreviewAsync(reader, reference, wildcards, requireAll, cancellationToken, false);

    public static async Task<ReferenceNameWordListConversion> PreviewAsync(IWordListReader reader, WordListReference reference,
        bool wildcards, bool requireAll, CancellationToken cancellationToken, bool normalizeQuotes, bool includeOriginalBytes = false)
    {
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();
        reference = WordListContract.CopyReference(reference);
        var loaded = await WordListResolver.ReadReferenceAsync(reader, reference, includeOriginalBytes, cancellationToken).ConfigureAwait(false);
        var (condition, issues) = ConvertEntries(loaded.Entries, wildcards, requireAll, normalizeQuotes, cancellationToken);
        return new(loaded.Source, condition, issues) { OriginalBytes = condition is null ? null : loaded.OriginalBytes };
    }

    internal static (NameCondition? Condition, ReferenceWordListIssue[] Issues) ConvertEntries(WordListEntry[] entries,
        bool wildcards, bool requireAll, bool normalizeQuotes, CancellationToken cancellationToken, bool includeDiagnostics = false,
        List<WordListEntry>? meanings = null)
    {
        var conditions = new List<NameCondition>(entries.Length);
        var issues = new List<ReferenceWordListIssue>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { conditions.Add(ReferenceBooleanNameExpression.Convert(normalizeQuotes ? ReferenceBooleanExpression.NormalizeReferenceQuotes(entry.Text) : entry.Text, wildcards)); }
            catch (ArgumentException error) { issues.Add(ReferenceExpressionDiagnostic.Issue(entry.Line, error, includeDiagnostics)); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (issues.Count != 0) return (null, issues.ToArray());
        try
        {
            if (meanings is not null)
                for (var i = 0; i < entries.Length; i++)
                    meanings.Add(new(entries[i].Line, RuleTextSuggestions.Summarize(conditions[i])));
            var condition = ReferenceBooleanNameExpression.Combine(requireAll ? NameConditionType.All : NameConditionType.Any, conditions);
            condition = NameConditions.Copy(condition);
            _ = NameConditions.Compile(condition, matchCase: false);
            cancellationToken.ThrowIfCancellationRequested();
            return (condition, []);
        }
        catch (ArgumentException error) { return (null, [new(0, error.Message)]); }
    }
}
