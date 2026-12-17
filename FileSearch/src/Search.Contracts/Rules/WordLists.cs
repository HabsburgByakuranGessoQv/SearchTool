using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Search.Contracts;

public enum WordListEncoding { Automatic, Utf8, Utf16LittleEndian, Utf16BigEndian, Utf32LittleEndian, Utf32BigEndian, Chinese }
public enum WordListKind { Content, Name }

public sealed record WordListReference
{
    public string Path { get; init; } = "";
    public WordListEncoding Encoding { get; init; }
    public bool MatchWholeName { get; init; } = true;
    public string? PreviewSha256 { get; init; }
}

public sealed record WordListSnapshot
{
    public string Path { get; init; } = "";
    public string Encoding { get; init; } = "";
    public long Bytes { get; init; }
    public string Sha256 { get; init; } = "";
    public DateTimeOffset Modified { get; init; }
    public DateTimeOffset LoadedAt { get; init; }
    public int Entries { get; init; }
    public bool ChangedSincePreview { get; init; }
}

public sealed record WordListEntry(int Line, string Text);
public sealed record WordListPreviewRequest(WordListReference Reference, WordListKind Kind);
public sealed record WordListPreview(WordListSnapshot Source, WordListEntry[] Sample)
{
    public bool? HasNameBooleanWords { get; init; }
}
public sealed record ReferenceWordListRequest(WordListReference Reference, bool Wildcards, bool RequireAll)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CountMatchedRows { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NormalizeQuotes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeOriginalBytes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RegexOperands { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLineLength { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyDefaultNearGap { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLikeProfile { get; init; }
}
public sealed record ReferenceWordListIssue(int Line, string Reason)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RuleTextDiagnosticCode? Code { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RuleTextSuggestion[]? Suggestions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Column { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SpanLength { get; init; }
    public bool ValidLocation() => Column is null && SpanLength is null ||
        Line > 0 && Column is >= 1 and <= 4097 && SpanLength is >= 0 and <= 4096 && Column.Value + SpanLength.Value <= 4097;
    public string Describe() => (Line > 0 ? $"第 {Line:N0} 行" + (Column is { } column ? $"，第 {column:N0} 列附近" : "") + "：" : "") + Reason;
}
public sealed record ReferenceWordListConversion(WordListSnapshot Source, RuleCondition? Condition, ReferenceWordListIssue[] Issues)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? OriginalBytes { get; init; }
}
public sealed record ReferenceNameWordListConversion(WordListSnapshot Source, NameCondition? Condition, ReferenceWordListIssue[] Issues)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? OriginalBytes { get; init; }
}

public static class ReferenceWordListContract
{
    public const string SupportedStyledQuotes = "\u201C\u201D\u201E\u201F\u2033\u2036\u275D\u275E\u301D\u301E\u301F";
    public static void Validate(ReferenceWordListConversion result, WordListReference reference, int? legacyLikeProfile = null,
        bool countMatchedRows = false) =>
        Validate(result, reference, legacyLikeProfile, countMatchedRows, null, null, null);

    public static void Validate(ReferenceWordListConversion result, WordListReference reference, int? legacyLikeProfile,
        bool countMatchedRows, bool? wildcards, int? legacyLineLength, bool? referenceCase)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (legacyLikeProfile is < 0 or > 2) throw Invalid();
        reference = WordListContract.CopyReference(reference);
        _ = WordListContract.CopySnapshot(result.Source, reference);
        WordListContract.ValidateOriginalBytes(result.OriginalBytes, result.Source, result.Condition is not null);
        if (result.Issues is null || result.Issues.Length > result.Source.Entries ||
            (result.Issues.Length == 0) != (result.Condition is not null)) throw Invalid();
        var previous = 0;
        foreach (var issue in result.Issues)
        {
            if (issue is null || !issue.ValidLocation() || string.IsNullOrWhiteSpace(issue.Reason) || issue.Reason.Length > 512 ||
                issue.Line < 0 || issue.Line == 0 && result.Issues.Length != 1 || issue.Line != 0 && issue.Line <= previous)
                throw Invalid();
            previous = issue.Line;
        }
        if (result.Condition is null) return;
        ValidateCondition(result.Condition, result.Source.Entries, legacyLikeProfile, countMatchedRows, wildcards, legacyLineLength, referenceCase);
    }

    public static void ValidateCondition(RuleCondition condition, int entries, int? legacyLikeProfile = null,
        bool countMatchedRows = false) =>
        ValidateCondition(condition, entries, legacyLikeProfile, countMatchedRows, null, null, null);

    public static void ValidateCondition(RuleCondition root, int entries, int? legacyLikeProfile,
        bool countMatchedRows, bool? wildcards, int? legacyLineLength, bool? referenceCase)
    {
        if (root is null || entries is < 1 or > WordListContract.MaximumContentEntries || legacyLikeProfile is < 0 or > 2 ||
            (root.Type == ConditionType.LegacyMatchedRows) != countMatchedRows) throw Invalid();
        var nodes = 0; var words = 0; var characters = 0;
        Check(root, 1);
        if (LegacyFuzzyBudget.ExceededExpanded(root)) throw Invalid();
        void Check(RuleCondition condition, int depth)
        {
            if (condition is null || depth > 64 || ++nodes > 2048 || condition.Children is null || condition.Words is null ||
                condition.Children.Length > 2048 || condition.Words.Length > 4096 || condition.WholeWords ||
                condition.WordList is not null || condition.WordListSource is not null || condition.FileHash is not null ||
                condition.Type != ConditionType.FuzzyText && condition.FuzzyText is not null || condition.IncludeFileName || condition.IncludeFolderPath || condition.BodyLines is not null ||
                condition.BodyLineByLine || condition.Type != ConditionType.Near && (condition.MaximumGap is not null || condition.SeparateNearTerms) ||
                condition.Type != ConditionType.LineRange && condition.LineRange is not null ||
                condition.Type != ConditionType.LegacyWordPattern && condition.LegacyLineLength is not null ||
                condition.Type != ConditionType.VisualPattern && condition.VisualPattern is not null) throw Invalid();
            _ = LegacyRowCounting.Copy(condition, depth);
            if (condition.Type == ConditionType.LegacyMatchedRows)
            {
                if (condition.Children.Length != entries) throw Invalid();
                foreach (var child in condition.Children) Check(child, depth + 1);
            }
            else if (condition.Type == ConditionType.FuzzyText)
            {
                if (condition.RequireAll || condition.Children.Length != 0 || condition.Words.Length != 0 ||
                    legacyLikeProfile is null || condition.FuzzyText is not { } fuzzy || fuzzy.LegacyLikeProfile != legacyLikeProfile)
                    throw Invalid();
                _ = FuzzyTextContract.Copy(fuzzy);
                if (++words > 4096 || (characters += fuzzy.Text.Length) > 1048576) throw Invalid();
            }
            else if (condition.Type == ConditionType.VisualPattern)
            {
                if (condition.RequireAll || condition.Children.Length != 0 || condition.Words.Length != 0 ||
                    condition.VisualPattern is not { } pattern) throw Invalid();
                var visual = VisualPatternContract.CopyLegacy(pattern);
                if (referenceCase is { } expectedCase && visual.ReferenceCase != expectedCase) throw Invalid();
                if (++words > 4096 || (characters += visual.Parts.Sum(part => part.Text.Length)) > 1048576) throw Invalid();
            }
            else if (condition.Type == ConditionType.Near)
            {
                if (condition.RequireAll || condition.Children.Length != 0 || !condition.SeparateNearTerms ||
                    condition.MaximumGap is not { } gap || !NearConditionContract.IsValidGap(gap) ||
                    condition.Words is not [var first, var second] || !NearConditionContract.IsValidTerm(first) || !NearConditionContract.IsValidTerm(second) ||
                    (words += 2) > 4096 || (characters += first.Length + second.Length) > 1048576) throw Invalid();
            }
            else if (condition.Type == ConditionType.LegacyWordPattern)
            {
                if (condition.RequireAll || condition.Children.Length != 0 ||
                    condition.Words is not [var pattern] || !LegacyWordPatternContract.IsValid(pattern) ||
                    !LegacyWordPatternContract.IsValidLineLength(condition.LegacyLineLength) ||
                    (wildcards is { } enabled && (!enabled || condition.LegacyLineLength != legacyLineLength)) ||
                    ++words > 4096 || (characters += pattern.Length) > 1048576) throw Invalid();
            }
            else if (condition.Type == ConditionType.Words)
            {
                if (condition.Words.Length == 0 || condition.Children.Length != 0) throw Invalid();
                foreach (var word in condition.Words)
                    if (string.IsNullOrEmpty(word) || word.Length > 4096 || !PreviewLayoutContract.WellFormed(word) ||
                        ++words > 4096 || (characters += word.Length) > 1048576) throw Invalid();
            }
            else if (condition.Type is ConditionType.All or ConditionType.Any or ConditionType.Not or ConditionType.LineRange)
            {
                if (condition.RequireAll || condition.Words.Length != 0 || condition.Children.Length == 0 ||
                    condition.Type == ConditionType.Not && condition.Children.Length != 1 ||
                    condition.Type == ConditionType.LineRange && (condition.Children.Length != 1 || condition.LineRange?.IsValid() != true)) throw Invalid();
                foreach (var child in condition.Children) Check(child, depth + 1);
            }
            else throw Invalid();
        }
    }
    private static ArgumentException Invalid() => new("词表转换结果无法确认，请重试。" );
}

public static class LegacyWordPatternContract
{
    public const int ShortLineLength = 8192;
    public const int LongLineLength = 20480;

    public static bool IsValidLineLength(int? length) => length is null or ShortLineLength or LongLineLength;

    public static bool IsValid(string? pattern) => pattern is { Length: >= 3 and <= 256 } &&
        pattern[0] != '*' && pattern[^1] != '*' && pattern.Contains('*') &&
        !pattern.Contains("**", StringComparison.Ordinal) && pattern.Count(c => c == '*') <= 8 &&
        !pattern.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '?' or '<' or '>') &&
        (!pattern.Contains('"') || pattern.IndexOf("\"*\"", StringComparison.Ordinal) is var quote &&
            quote > 0 && quote + 3 < pattern.Length && pattern.Count(c => c == '"') == 2) &&
        PreviewLayoutContract.WellFormed(pattern);
}

public static class ReferenceNameWordListContract
{
    public static void Validate(ReferenceNameWordListConversion result, WordListReference reference) => Validate(result, reference, null);

    public static void Validate(ReferenceNameWordListConversion result, WordListReference reference, bool? wildcards)
    {
        ArgumentNullException.ThrowIfNull(result);
        reference = WordListContract.CopyReference(reference);
        _ = WordListContract.CopySnapshot(result.Source, reference);
        WordListContract.ValidateOriginalBytes(result.OriginalBytes, result.Source, result.Condition is not null);
        if (result.Issues is null || result.Issues.Length > result.Source.Entries ||
            (result.Issues.Length == 0) != (result.Condition is not null)) throw Invalid();
        var previous = 0;
        foreach (var issue in result.Issues)
        {
            if (issue is null || !issue.ValidLocation() || string.IsNullOrWhiteSpace(issue.Reason) || issue.Reason.Length > 512 ||
                issue.Line < 0 || issue.Line == 0 && result.Issues.Length != 1 || issue.Line != 0 && issue.Line <= previous)
                throw Invalid();
            previous = issue.Line;
        }
        if (result.Condition is null) return;
        ValidateCondition(result.Condition, wildcards);
    }

    public static void ValidateCondition(NameCondition condition) => ValidateCondition(condition, null);

    public static void ValidateCondition(NameCondition root, bool? wildcards)
    {
        if (root is null) throw Invalid();
        var nodes = 0; var parts = 0; var characters = 0;
        Check(root, 1);
        void Check(NameCondition condition, int depth)
        {
            if (condition is null || depth > 8 || ++nodes > NameCondition.MaximumNodes || condition.Text is null ||
                condition.Text.Length > 1024 || (characters += condition.Text.Length) > 8192 ||
                !PreviewLayoutContract.WellFormed(condition.Text) || condition.Parts is null || condition.Parts.Length > 64 ||
                (parts += condition.Parts.Length) > NameCondition.MaximumParts ||
                condition.Children is null || condition.Children.Length > 64 || condition.FromStart || condition.ToEnd ||
                condition.WholeWords || condition.WordList is not null || condition.WordListSource is not null) throw Invalid();
            if (condition.Type == NameConditionType.Contains)
            {
                if (condition.Text.Length == 0 || condition.Parts.Length != 0 || condition.Children.Length != 0) throw Invalid();
            }
            else if (condition.Type == NameConditionType.Pattern)
            {
                if (wildcards == false || condition.Text.Length != 0 || condition.Children.Length != 0 || condition.Parts.Length == 0 ||
                    condition.Parts.Length == 1 && condition.Parts[0]?.Type == NamePartType.Text) throw Invalid();
                var wordStart = condition.Parts[0]?.Type == NamePartType.LegacyWordStart;
                var wordEnd = condition.Parts[^1]?.Type == NamePartType.LegacyWordEnd;
                if (condition.Parts.Length <= (wordStart ? 1 : 0) + (wordEnd ? 1 : 0)) throw Invalid();
                for (var i = 0; i < condition.Parts.Length; i++)
                {
                    var part = condition.Parts[i];
                    if (part?.Text is null) throw Invalid();
                    if (part.Type == NamePartType.Text)
                    {
                        if (part.Text.Length is < 1 or > 1024 || (characters += part.Text.Length) > 8192 ||
                            !PreviewLayoutContract.WellFormed(part.Text) || i > 0 && condition.Parts[i - 1].Type == NamePartType.Text)
                            throw Invalid();
                    }
                    else if (part.Text.Length != 0 || !(part.Type switch
                    {
                        NamePartType.LegacyWordStart => i == 0,
                        NamePartType.LegacyWordEnd => i == condition.Parts.Length - 1,
                        NamePartType.LegacyCharacter => true,
                        NamePartType.AnyText => (condition.Parts.Length == 1 || wordStart || wordEnd || i > 0 && i < condition.Parts.Length - 1) &&
                            (i == 0 || condition.Parts[i - 1].Type != NamePartType.AnyText),
                        _ => false
                    })) throw Invalid();
                }
            }
            else if (condition.Type is NameConditionType.All or NameConditionType.Any or NameConditionType.Not)
            {
                if (condition.Text.Length != 0 || condition.Parts.Length != 0 || condition.Children.Length == 0 ||
                    condition.Type == NameConditionType.Not && condition.Children.Length != 1) throw Invalid();
                foreach (var child in condition.Children) Check(child, depth + 1);
            }
            else throw Invalid();
        }
    }
    private static ArgumentException Invalid() => new("名称词表转换结果无法确认，请重试。");
}

public static class WordListContract
{
    public const int MaximumBytes = 1024 * 1024;
    public const int MaximumContentEntries = 4096;

    internal static void ValidateOriginalBytes(byte[]? bytes, WordListSnapshot source, bool converted)
    {
        if (bytes is null) return;
        if (!converted || bytes.Length != source.Bytes ||
            !Convert.ToHexString(SHA256.HashData(bytes)).Equals(source.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("原词表内容无法确认，请重新检查。");
    }

    public static bool ContainsBooleanWords(string text)
    {
        var start = 0;
        for (var index = 0; index <= text.Length; index++)
        {
            if (index < text.Length && !char.IsWhiteSpace(text[index]) && text[index] is not ('(' or ')')) continue;
            var word = text.AsSpan(start, index - start);
            if (word.SequenceEqual("AND") || word.SequenceEqual("OR") || word.SequenceEqual("NOT")) return true;
            start = index + 1;
        }
        return false;
    }

    public static WordListReference CopyReference(WordListReference value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!Enum.IsDefined(value.Encoding) || string.IsNullOrWhiteSpace(value.Path) || value.Path.Length > 32767 ||
            value.Path.Any(char.IsControl) || !PreviewLayoutContract.WellFormed(value.Path) || !System.IO.Path.IsPathFullyQualified(value.Path)) throw Invalid();
        var spelling = value.Path.Replace('/', '\\');
        if (spelling.StartsWith(@"\\", StringComparison.Ordinal) || spelling.StartsWith(@"\??\", StringComparison.Ordinal) ||
            spelling.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) || spelling.Length < 3 ||
            !char.IsAsciiLetter(spelling[0]) || spelling[1] != ':' || spelling[2] != '\\' || spelling[2..].Contains(':') ||
            value.PreviewSha256 is not null && !Hash(value.PreviewSha256)) throw Invalid();
        return value with { Path = System.IO.Path.GetFullPath(spelling) };
    }

    // Only the drive letter is inherently case-insensitive; directory entries may not be.
    public static string SourcePathKey(string normalizedPath)
    {
        ArgumentNullException.ThrowIfNull(normalizedPath);
        if (normalizedPath.Length < 3 || !char.IsAsciiLetter(normalizedPath[0]) || normalizedPath[1] != ':' || normalizedPath[2] != '\\')
            throw Invalid();
        return char.ToUpperInvariant(normalizedPath[0]) + normalizedPath[1..];
    }

    public static WordListSnapshot CopySnapshot(WordListSnapshot value, WordListReference reference)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Path != reference.Path || string.IsNullOrWhiteSpace(value.Encoding) || value.Encoding.Length > 32 ||
            value.Bytes is < 1 or > MaximumBytes || !Hash(value.Sha256) || value.Entries is < 1 or > 4096 ||
            value.LoadedAt == default || value.Modified == default ||
            value.ChangedSincePreview != (reference.PreviewSha256 is not null && !string.Equals(reference.PreviewSha256, value.Sha256, StringComparison.OrdinalIgnoreCase))) throw Invalid();
        return value with { };
    }

    private static bool Hash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static ArgumentException Invalid() => new("词表来源信息无效，请重新选择本机词表文件。");
}
