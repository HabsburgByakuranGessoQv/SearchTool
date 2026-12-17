using Search.Contracts;
using System.Text.Json;

namespace Search.Application;

/// <summary>Prepares one complete conversion; a failed line never yields a partial rule.</summary>
public static class ReferenceWordListConverter
{
    public static Task<ReferenceWordListConversion> PreviewAsync(IWordListReader reader, WordListReference reference,
        bool wildcards, bool requireAll, CancellationToken cancellationToken = default) =>
        PreviewAsync(reader, reference, wildcards, requireAll, cancellationToken, false);

    public static async Task<ReferenceWordListConversion> PreviewAsync(IWordListReader reader, WordListReference reference,
        bool wildcards, bool requireAll, CancellationToken cancellationToken, bool normalizeQuotes, bool includeOriginalBytes = false,
        bool regexOperands = false, int? legacyLineLength = null, int? legacyDefaultNearGap = null, int? legacyLikeProfile = null,
        bool countMatchedRows = false)
    {
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();
        if (!LegacyWordPatternContract.IsValidLineLength(legacyLineLength) ||
            legacyLineLength is not null && (!wildcards || regexOperands))
            throw new ArgumentException("旧版长行设置只适用于启用了可变文字的正文词表。");
        if (!NearConditionContract.IsValidLegacyDefault(legacyDefaultNearGap, regexOperands))
            throw new ArgumentException("旧词距须为 0 至 32768，仅适用于普通正文词表。");
        if (legacyLikeProfile is < 0 or > 2 || legacyLikeProfile is not null && regexOperands)
            throw new ArgumentException("旧版相似方式无效，仅适用于普通正文词表。");
        reference = WordListContract.CopyReference(reference);
        var loaded = await WordListResolver.ReadReferenceAsync(reader, reference, includeOriginalBytes, cancellationToken).ConfigureAwait(false);
        var (condition, issues) = ConvertEntries(loaded.Entries, wildcards, requireAll, normalizeQuotes, cancellationToken,
            regexOperands, legacyLineLength: legacyLineLength, legacyDefaultNearGap: legacyDefaultNearGap,
            legacyLikeProfile: legacyLikeProfile, countMatchedRows: countMatchedRows);
        return new(loaded.Source, condition, issues) { OriginalBytes = condition is null ? null : loaded.OriginalBytes };
    }

    internal static (RuleCondition? Condition, ReferenceWordListIssue[] Issues) ConvertEntries(WordListEntry[] entries,
        RuleTextSource source, CancellationToken cancellationToken, bool allowExpandedLegacy = true) =>
        ConvertEntries(entries, source.Wildcards, source.RequireAll, source.NormalizeQuotes, cancellationToken,
            source.RegexOperands, source.ReferenceCase, source.LegacyLineLength, source.LegacyDefaultNearGap, source.LegacyLikeProfile,
            source.CountMatchedRows, allowExpandedLegacy);

    internal static (RuleCondition? Condition, ReferenceWordListIssue[] Issues) ConvertEntries(WordListEntry[] entries,
        bool wildcards, bool requireAll, bool normalizeQuotes, CancellationToken cancellationToken, bool regexOperands = false,
        bool referenceCase = true, int? legacyLineLength = null, int? legacyDefaultNearGap = null, int? legacyLikeProfile = null,
        bool countMatchedRows = false, bool allowExpandedLegacy = true, bool includeDiagnostics = false,
        List<WordListEntry>? meanings = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (countMatchedRows && entries.Length is < 1 or > LegacyRowCounting.MaximumRows)
            return (null, [new(0, $"逐行计数词表需要 1 至 {LegacyRowCounting.MaximumRows} 条有效行。")]);
        var (conditions, issues) = ConvertRows(entries, wildcards, normalizeQuotes, cancellationToken, regexOperands,
            referenceCase, legacyLineLength, legacyDefaultNearGap, legacyLikeProfile, allowExpandedLegacy, includeDiagnostics);
        if (issues.Length != 0) return (null, issues);
        if (meanings is not null)
            for (var i = 0; i < entries.Length; i++)
                meanings.Add(new(entries[i].Line, RuleTextSuggestions.Summarize(conditions[i])));
        // The dedicated discriminator prevents older consumers from silently treating the
        // children as an ordinary group. In this mode even one or repeated rows stay separate.
        var condition = countMatchedRows
            ? new RuleCondition { Type = ConditionType.LegacyMatchedRows, RequireAll = requireAll, Children = conditions,
                LegacyRows = new() { Lines = entries.Select(entry => entry.Line).ToArray() } }
            : ReferenceBooleanExpression.Combine(requireAll ? ConditionType.All : ConditionType.Any, conditions);
        try
        {
            condition = allowExpandedLegacy ? RuleTemplates.CopyExpandedLegacy(condition) : RuleTemplates.CopyPreviousBudget(condition);
            RuleTemplates.Validate(condition, false, allowExpandedLegacy);
            if (JsonSerializer.SerializeToUtf8Bytes(condition, Protocol.Json).Length > Protocol.MaxFrameBytes)
                throw new ArgumentException("转换后的条件过大，请拆分词表。" );
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return (null, [new(0, error is JsonException ? "转换后的条件嵌套过深，请简化词表。" : error.Message)]);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return (condition, []);
    }

    // Keep each physical entry separate before the ordinary converter combines literals.
    // A caller must still validate and freeze the full execution representation before use.
    internal static (RuleCondition[] Rows, ReferenceWordListIssue[] Issues) ConvertRows(WordListEntry[] entries,
        bool wildcards, bool normalizeQuotes, CancellationToken cancellationToken, bool regexOperands = false,
        bool referenceCase = true, int? legacyLineLength = null, int? legacyDefaultNearGap = null, int? legacyLikeProfile = null,
        bool allowExpandedLegacy = true, bool includeDiagnostics = false)
    {
        var conditions = new List<RuleCondition>(entries.Length);
        var issues = new List<ReferenceWordListIssue>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var expression = normalizeQuotes ? ReferenceBooleanExpression.NormalizeReferenceQuotes(entry.Text) : entry.Text;
                conditions.Add(ReferenceBooleanExpression.Convert(expression, wildcards, regexOperands, referenceCase, legacyLineLength,
                    legacyDefaultNearGap, legacyLikeProfile, allowExpandedLegacy: allowExpandedLegacy));
            }
            catch (ArgumentException error) { issues.Add(ReferenceExpressionDiagnostic.Issue(entry.Line, error, includeDiagnostics)); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return issues.Count == 0 ? (conditions.ToArray(), []) : ([], issues.ToArray());
    }
}
