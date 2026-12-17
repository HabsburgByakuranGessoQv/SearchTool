using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

public sealed record RuleTextExportRequest(string RuleId, string ExpectedToken);
public sealed record RuleTextEditorRequest(string RuleId, string ExpectedToken, WordListKind Kind);
public sealed record RuleTextEditorDocument(WordListKind Kind, string Sha256, string Encoding, int CodePage, int Preamble);
public sealed record RuleTextEditRequest(RuleTextEditorRequest Document, WordListEntry[] Replacements)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? NormalizeQuotes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChangeLegacyLineLength { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLineLength { get; init; }
    // Null preserves the saved relationship between word-list rows.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RequireAll { get; init; }
    // Null preserves the saved interpretation. False explicitly returns to ordinary counting.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CountMatchedRows { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChangeLegacyLikeProfile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLikeProfile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChangeLegacyDefaultNearGap { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyDefaultNearGap { get; init; }
    // Whole-text edits carry text in the source's encoding, without a BOM.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? DocumentBytes { get; init; }
}
public sealed record RuleTextSelectionRequest(RuleTextEditRequest Edit, int[] Lines);
public sealed record RuleTextRowSample(string Text, string FileName = "", string Folder = "")
{
    public const int MaximumText = 16 * 1024;
    public const int MaximumLocation = 4096;
}
public sealed record RuleTextRowTrialRequest(RuleTextEditorRequest Document, string Expression, RuleTextRowSample[] Samples)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? NormalizeQuotes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChangeLegacyLineLength { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLineLength { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public TextLineEndingMode TextLineEndings { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChangeLegacyLikeProfile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLikeProfile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChangeLegacyDefaultNearGap { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyDefaultNearGap { get; init; }
}
public sealed record RuleTextRowTrialResult(WordListKind Kind, NameCondition? Name, RuleCondition? Body, MatchStatus[] Results, bool TimedOut = false);
public enum RuleTextVisualKind { Contains, All, Any, Not, LineRange, VisualPattern, Near, LegacyLike, LegacyNamePattern, LegacyBodyPattern }
public sealed record RuleTextNear(string First, string Second, int MaximumGap);
public sealed record RuleTextVisualNode(RuleTextVisualKind Kind, string Text, RuleTextVisualNode[] Children)
{
    public const int MaximumNodes = 256;
    public const int MaximumDepth = 8;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ContentLineRange? LineRange { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VisualPatternSpec? VisualPattern { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RuleTextNear? Near { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NamePart[]? NameParts { get; init; }
}
public sealed record RuleTextVisualRequest(RuleTextEditorRequest Document, string? Expression, RuleTextVisualNode? Condition)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? NormalizeQuotes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChangeLegacyLineLength { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLineLength { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChangeLegacyLikeProfile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLikeProfile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChangeLegacyDefaultNearGap { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyDefaultNearGap { get; init; }
}
public sealed record RuleTextVisualPreview(RuleTextVisualNode? Condition, string? Expression);
public sealed record RuleTextExportPart(WordListKind Kind, string? Sha256, string? Encoding, int Entries, string[] Sample, string? Reason)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RuleTextSource? GeneratedSource { get; init; }
}
public sealed record RuleTextImportRequest(WordListKind Kind, WordListReference? File, string? Text,
    bool Wildcards, bool RequireAll, bool NormalizeQuotes)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeDiagnostics { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeLineMeanings { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CountMatchedRows { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RegexOperands { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLineLength { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyDefaultNearGap { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLikeProfile { get; init; }
}
public sealed record RuleTextMergeRequest(WordListKind Kind, RuleTextSource[] Sources, bool RequireAll)
{
    public const int MaximumSources = 9;
}
public sealed record RuleTextImportPreview(WordListKind Kind, string Encoding, int Entries, WordListEntry[] Sample,
    RuleTextSource? Source, NameCondition? NameCondition, RuleCondition? BodyCondition, ReferenceWordListIssue[] Issues)
{
    // Invalid input cannot provide a saveable source. Bind diagnostics to the bytes actually parsed.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DiagnosticSha256 { get; init; }
    // Display only. Never used as the saved source or as execution conditions.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WordListEntry[]? LineMeanings { get; init; }
    public const int MaximumPastedCharacters = 128 * 1024;
}

public enum RuleTextDiagnosticCode { Quotes, NeedGap, NeedProfile, MissingClose }
public sealed record RuleTextSuggestion(string Kind, string Text, string Meaning)
{
    // A successful reparse is not proof of the author's intent.
    public bool Safe => false;
}

/// <summary>The exact local text and the options needed to interpret it.</summary>
public sealed record RuleTextSource(string Base64, string Sha256, WordListEncoding Encoding, bool Wildcards, bool RequireAll, bool NormalizeQuotes)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CountMatchedRows { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RegexOperands { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReferenceCase { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLineLength { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyDefaultNearGap { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyLikeProfile { get; init; }

    public byte[] ReadBytes()
    {
        const int maximumBase64 = (WordListContract.MaximumBytes + 2) / 3 * 4;
        if (!Enum.IsDefined(Encoding) || RegexOperands && Wildcards || !LegacyWordPatternContract.IsValidLineLength(LegacyLineLength) ||
            LegacyLineLength is not null && !Wildcards || !NearConditionContract.IsValidLegacyDefault(LegacyDefaultNearGap, RegexOperands) ||
            LegacyLikeProfile is not null && (LegacyLikeProfile is < 0 or > 2 || RegexOperands) ||
            Base64 is not { Length: > 0 and <= maximumBase64 }) throw Invalid();
        byte[] bytes;
        try { bytes = Convert.FromBase64String(Base64); }
        catch (FormatException error) { throw Invalid(error); }
        if (bytes.Length is < 1 or > WordListContract.MaximumBytes ||
            !Convert.ToHexString(SHA256.HashData(bytes)).Equals(Sha256, StringComparison.OrdinalIgnoreCase)) throw Invalid();
        return bytes;
    }

    public static string NameKey(NameCondition condition) => Hash(condition);

    public static string BodyKey(RuleCondition condition) =>
        Hash(condition with { IncludeFileName = false, IncludeFolderPath = false, BodyLines = null, BodyLineByLine = false });

    public static RuleSet RetainMatching(RuleSet rule, RuleSet? previous)
    {
        if (previous is null || previous.Id != rule.Id || previous.NameTextSource is null && previous.BodyTextSource is null &&
            previous.BodyFileListSnapshot is null) return rule;
        return rule with
        {
            NameTextSource = rule.NameTextSource ?? (previous.NameTextSource is not null && rule.NameCondition is { } name &&
                previous.NameCondition is { } original && NameKey(name) == NameKey(original) ? previous.NameTextSource : null),
            BodyTextSource = rule.BodyTextSource ?? (rule.BodyFileListSnapshot is null && !rule.NameOnly && !previous.NameOnly && previous.BodyTextSource is not null &&
                BodyKey(rule.Condition) == BodyKey(previous.Condition) ? previous.BodyTextSource : null),
            BodyFileListSnapshot = rule.BodyFileListSnapshot ?? (rule.BodyTextSource is null && !rule.NameOnly && !previous.NameOnly &&
                previous.BodyFileListSnapshot is not null && BodyKey(rule.Condition) == BodyKey(previous.Condition)
                ? previous.BodyFileListSnapshot : null)
        };
    }

    private static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Protocol.Json)));
    private static ArgumentException Invalid(Exception? inner = null) => new("词表原文格式无效，请重新导入。", inner);
}
