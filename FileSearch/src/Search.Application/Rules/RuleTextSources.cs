using Search.Contracts;
using System.Security.Cryptography;
using System.Text;

namespace Search.Application;

public static class RuleTextSources
{
    private const string ConflictingLikeProfiles = "相似条件使用了不同方式，无法生成一份词表。";
    private const string ConflictingLineLengths = "可变文字使用了不同行处理方式，无法生成一份词表。";
    private static bool MatchesName(RuleTextSource source, WordListEntry[] entries, NameCondition? expected, CancellationToken token = default)
    {
        if (expected is null || source.CountMatchedRows || source.RegexOperands || source.ReferenceCase || source.LegacyLineLength is not null ||
            source.LegacyDefaultNearGap is not null || source.LegacyLikeProfile is not null) return false;
        var (condition, _) = ReferenceNameWordListConverter.ConvertEntries(entries, source.Wildcards,
            source.RequireAll, source.NormalizeQuotes, token);
        return condition is not null && RuleTextSource.NameKey(condition) == RuleTextSource.NameKey(expected);
    }

    private static bool MatchesBody(RuleTextSource source, WordListEntry[] entries, RuleCondition expected, CancellationToken token = default,
        bool allowExpandedLegacy = true)
    {
        var (condition, _) = ReferenceWordListConverter.ConvertEntries(entries, source, token, allowExpandedLegacy);
        return condition is not null && RuleTextSource.BodyKey(condition) == RuleTextSource.BodyKey(expected);
    }

    public static void Validate(RuleSet rule) => ValidateCore(rule, allowExpandedLegacy: true);

    public static void ValidateExpandedLegacy(RuleSet rule) => ValidateCore(rule, allowExpandedLegacy: true);

    private static void ValidateCore(RuleSet rule, bool allowExpandedLegacy)
    {
        ReferenceFileListRules.Validate(rule);
        try
        {
            if (rule.NameTextSource is { } name && !MatchesName(name, Read(name).Entries, rule.NameCondition) ||
                rule.BodyTextSource is { } body && (rule.NameOnly || !MatchesBody(body, Read(body).Entries, rule.Condition,
                    allowExpandedLegacy: allowExpandedLegacy)))
                throw new ArgumentException("词表原文与当前查找条件不一致，请重新导入。");
        }
        catch (InvalidDataException error) { throw new ArgumentException(error.Message, error); }
    }

    public static RuleTextExportPart[] PreviewExport(RuleSet rule, CancellationToken cancellationToken = default) =>
        PreviewExportCore(rule, cancellationToken, allowExpandedLegacy: true);

    internal static RuleTextExportPart[] PreviewExpandedLegacyExport(RuleSet rule, CancellationToken cancellationToken = default) =>
        PreviewExportCore(rule, cancellationToken, allowExpandedLegacy: true);

    private static RuleTextExportPart[] PreviewExportCore(RuleSet rule, CancellationToken cancellationToken, bool allowExpandedLegacy)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parts = new List<RuleTextExportPart>(2);
        if (rule.NameCondition is not null) parts.Add(Preview(WordListKind.Name, rule.NameTextSource));
        if (!rule.NameOnly) parts.Add(Preview(WordListKind.Content, rule.BodyTextSource));
        cancellationToken.ThrowIfCancellationRequested();
        return parts.ToArray();

        RuleTextExportPart Preview(WordListKind kind, RuleTextSource? source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var generated = source is null;
                if (generated)
                {
                    if (kind == WordListKind.Content && rule.BodyFileListSnapshot is not null)
                        return Unavailable(kind, "此条件包含词表来源，暂不能转换为单份词表。");
                    source = Generate(kind, rule, cancellationToken, allowExpandedLegacy);
                }
                var verifiedSource = source ?? throw new ArgumentException("无法生成词表。");
                var (entries, encoding) = Read(verifiedSource, cancellationToken);
                var matches = kind == WordListKind.Name ? MatchesName(verifiedSource, entries, rule.NameCondition, cancellationToken) :
                    MatchesBody(verifiedSource, entries, rule.Condition, cancellationToken, allowExpandedLegacy);
                cancellationToken.ThrowIfCancellationRequested();
                return matches
                    ? new RuleTextExportPart(kind, verifiedSource.Sha256, encoding, entries.Length, entries.Take(4).Select(entry => entry.Text).ToArray(), null)
                        { GeneratedSource = generated ? verifiedSource : null }
                    : Unavailable(kind, generated ? "此条件暂不能转换为可确认的词表。" : "原词表与当前条件不同，请重新导入后再导出。");
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException)
            {
                var reason = source is null && error.Message is (ConflictingLikeProfiles or ConflictingLineLengths)
                    ? error.Message : source is null ? "此条件暂不能转换为可确认的词表。" : "无法核对词表，请检查条件后重试。";
                return Unavailable(kind, reason);
            }
        }
    }

    private static RuleTextSource Generate(WordListKind kind, RuleSet rule, CancellationToken cancellationToken, bool allowExpandedLegacy)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = new RuleTextSource("", "", WordListEncoding.Utf8, false, false, false);
        string expression;
        if (kind == WordListKind.Name && rule.NameCondition is { } name)
        {
            try { expression = RuleTextVisual.WriteVerifiedName(options, name); }
            catch (ArgumentException)
            {
                options = options with { Wildcards = true };
                expression = RuleTextVisual.WriteVerifiedName(options, name);
            }
        }
        else if (kind == WordListKind.Content && !rule.NameOnly)
        {
            // New body imports always use reference-case interpretation.
            options = options with { ReferenceCase = true };
            var pending = new Stack<RuleCondition>();
            pending.Push(allowExpandedLegacy ? RuleTemplates.CopyExpandedLegacy(rule.Condition) : RuleTemplates.CopyPreviousBudget(rule.Condition));
            var profiles = new HashSet<int>();
            var lineLengths = new HashSet<int?>();
            while (pending.TryPop(out var node))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (node.FuzzyText?.LegacyLikeProfile is { } profile) profiles.Add(profile);
                if (node.Type == ConditionType.LegacyWordPattern) lineLengths.Add(node.LegacyLineLength);
                foreach (var child in node.Children) pending.Push(child);
            }
            if (profiles.Count > 1) throw new ArgumentException(ConflictingLikeProfiles);
            if (lineLengths.Count > 1) throw new ArgumentException(ConflictingLineLengths);
            if (profiles.Count == 1) options = options with { LegacyLikeProfile = profiles.Single() };
            if (lineLengths.Count == 1) options = options with { Wildcards = true, LegacyLineLength = lineLengths.Single() };
            if (rule.Condition.Type == ConditionType.LegacyMatchedRows)
            {
                var rows = LegacyRowCounting.Copy(rule.Condition) ?? throw new ArgumentException("逐行条件无效。");
                options = options with { CountMatchedRows = true, RequireAll = rule.Condition.RequireAll };
                var text = new StringBuilder();
                var nextLine = 1;
                for (var index = 0; index < rows.Lines.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var blankLines = rows.Lines[index] - nextLine;
                    if (blankLines > (WordListContract.MaximumBytes - text.Length) / 2)
                        throw new ArgumentException("词表行号过大，无法生成词表。");
                    for (var blank = 0; blank < blankLines; blank++)
                    {
                        if ((blank & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                        text.Append("\r\n");
                    }
                    text.Append(RuleTextVisual.WriteVerifiedBody(options, rule.Condition.Children[index], allowExpandedLegacy)).Append("\r\n");
                    if (text.Length > WordListContract.MaximumBytes) throw new ArgumentException("生成的词表过大。");
                    nextLine = checked(rows.Lines[index] + 1);
                }
                expression = text.ToString();
            }
            else if (allowExpandedLegacy && LegacyFuzzyBudget.Exceeded147(rule.Condition) &&
                rule.Condition.Type is ConditionType.All or ConditionType.Any)
            {
                // One expression per child keeps the original top-level relation without
                // forcing an entire large condition into a single editable line.
                options = options with { RequireAll = rule.Condition.Type == ConditionType.All };
                var text = new StringBuilder();
                foreach (var child in rule.Condition.Children)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    text.Append(RuleTextVisual.WriteVerifiedBody(options, child, allowExpandedLegacy: true)).Append("\r\n");
                    if (text.Length > WordListContract.MaximumBytes) throw new ArgumentException("生成的词表过大。");
                }
                expression = text.ToString();
            }
            else expression = RuleTextVisual.WriteVerifiedBody(options, rule.Condition, allowExpandedLegacy) + "\r\n";
        }
        else throw new ArgumentException("无法生成词表。");
        if (kind == WordListKind.Name) expression += "\r\n";
        cancellationToken.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(expression) > WordListContract.MaximumBytes - 3)
            throw new ArgumentException("生成的词表过大。");
        var payload = new UTF8Encoding(true, true).GetPreamble().Concat(Encoding.UTF8.GetBytes(expression)).ToArray();
        return options with { Base64 = Convert.ToBase64String(payload), Sha256 = Convert.ToHexString(SHA256.HashData(payload)) };
    }

    private static RuleTextExportPart Unavailable(WordListKind kind, string reason) => new(kind, null, null, 0, [], reason);

    private static (WordListEntry[] Entries, string Encoding) Read(RuleTextSource source, CancellationToken cancellationToken = default) =>
        WordListText.Read(source.ReadBytes(), source.Encoding, WordListKind.Content, cancellationToken);
}
