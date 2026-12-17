using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Search.Client.ConditionFiles;
using Search.Contracts;

namespace Search.Client;

public sealed record RuleTextExample(string Name, RuleTextRowSample Sample, bool ExpectedMatch);
public sealed record RuleTextExampleSet(string Expression, WordListKind Kind, string InterpretationKey, RuleTextExample[] Examples)
{
    public TextLineEndingMode TextLineEndings { get; init; }
}

// Local user artifact, not a rule or executable request. No saved outcomes are
// trusted. Consumers must re-evaluate samples against the exact interpretation.
public static class RuleTextExampleFile
{
    public const int MaximumBytes = 2 * 1024 * 1024;
    public const int MaximumExamples = 64;
    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 6 };

    public static async Task<RuleTextExampleSet> ReadAsync(string path, CancellationToken token = default) =>
        Decode(await ReadBytesAsync(path, token).ConfigureAwait(false));

    public static async Task<byte[]> ReadBytesAsync(string path, CancellationToken token)
    {
        path = LocalPath.ValidateSource(ShellClient.ValidatePath(path));
        await using var input = ResultSourceFile.OpenRead(path, 65536);
        if (input.Length is < 2 or > MaximumBytes) throw new IOException("正反例文件为空或过大。");
        var bytes = new byte[checked((int)input.Length)];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (await input.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0)
            throw new IOException("正反例文件读取期间发生变化。");
        token.ThrowIfCancellationRequested();
        return bytes;
    }

    public static RuleTextExampleSet Copy(RuleTextExampleSet value)
    {
        if (value is null || !Enum.IsDefined(value.Kind) || !Enum.IsDefined(value.TextLineEndings) ||
            value.Kind == WordListKind.Name && value.TextLineEndings != TextLineEndingMode.All ||
            !Text(value.Expression, 4096, singleLine: true) || value.Expression.Length == 0 ||
            value.InterpretationKey is not { Length: 64 } key || key.Any(c => !char.IsAsciiHexDigit(c) || char.IsUpper(c)) ||
            value.Examples is not { Length: >= 1 and <= MaximumExamples }) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var examples = new RuleTextExample[value.Examples.Length];
        for (var index = 0; index < examples.Length; index++)
        {
            var item = value.Examples[index];
            if (item is null || !Text(item.Name, 80, singleLine: true) || string.IsNullOrWhiteSpace(item.Name) || !names.Add(item.Name) ||
                item.Sample is not { } sample || !Text(sample.Text, value.Kind == WordListKind.Name ? RuleTextRowSample.MaximumLocation : RuleTextRowSample.MaximumText,
                    singleLine: value.Kind == WordListKind.Name) || !Text(sample.FileName, RuleTextRowSample.MaximumLocation, true) ||
                !Text(sample.Folder, RuleTextRowSample.MaximumLocation, true)) throw Invalid();
            examples[index] = item with { Sample = sample with { } };
        }
        return value with { Examples = examples };
    }

    public static byte[] Encode(RuleTextExampleSet value)
    {
        var copy = Copy(value);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject(); writer.WriteNumber("version", copy.TextLineEndings == TextLineEndingMode.All ? 1 : 2);
            writer.WriteString("expression", copy.Expression); writer.WriteString("kind", copy.Kind.ToString());
            if (copy.TextLineEndings != TextLineEndingMode.All) writer.WriteString("textLineEndings", copy.TextLineEndings.ToString());
            writer.WriteString("interpretationKey", copy.InterpretationKey); writer.WriteStartArray("examples");
            foreach (var item in copy.Examples)
            {
                writer.WriteStartObject(); writer.WriteString("name", item.Name); writer.WriteBoolean("expectedMatch", item.ExpectedMatch);
                writer.WriteString("text", item.Sample.Text); writer.WriteString("fileName", item.Sample.FileName);
                writer.WriteString("folder", item.Sample.Folder); writer.WriteEndObject();
            }
            writer.WriteEndArray(); writer.WriteEndObject();
        }
        if (stream.Length > MaximumBytes) throw Invalid();
        return stream.ToArray();
    }

    public static RuleTextExampleSet Decode(byte[] bytes)
    {
        if (bytes is not { Length: >= 2 and <= MaximumBytes }) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(bytes, JsonOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var versionValue) ||
                !versionValue.TryGetInt32(out var version)) throw Invalid();
            if (version == 1) Fields(root, ["version", "expression", "kind", "interpretationKey", "examples"]);
            else if (version == 2) Fields(root, ["version", "expression", "kind", "textLineEndings", "interpretationKey", "examples"]);
            else throw Invalid();
            var kind = String(root, "kind") switch { "Name" => WordListKind.Name, "Content" => WordListKind.Content, _ => throw Invalid() };
            var lineEndings = TextLineEndingMode.All;
            if (version == 2 && (!Enum.TryParse(String(root, "textLineEndings"), out lineEndings) ||
                !Enum.IsDefined(lineEndings) || lineEndings == TextLineEndingMode.All ||
                String(root, "textLineEndings") != lineEndings.ToString())) throw Invalid();
            var entries = root.GetProperty("examples");
            if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() is < 1 or > MaximumExamples) throw Invalid();
            var examples = new List<RuleTextExample>();
            foreach (var item in entries.EnumerateArray())
            {
                Fields(item, ["name", "expectedMatch", "text", "fileName", "folder"]);
                examples.Add(new(String(item, "name"), new(String(item, "text"), String(item, "fileName"), String(item, "folder")),
                    item.GetProperty("expectedMatch").GetBoolean()));
            }
            return Copy(new(String(root, "expression"), kind, String(root, "interpretationKey"), examples.ToArray()) { TextLineEndings = lineEndings });
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or OverflowException)
        { throw new ArgumentException("正反例文件格式无效，未导入任何样本。", error); }
    }

    public static void RequireSameInterpretation(RuleTextExampleSet examples, string expression, WordListKind kind, string interpretationKey,
        TextLineEndingMode lineEndings = TextLineEndingMode.All)
    {
        var copy = Copy(examples);
        if (copy.Expression != expression || copy.Kind != kind)
            throw new ArgumentException("正反例所属条目或解释选项不同，未自动替换条件或采纳旧结果。");
        if (copy.TextLineEndings != lineEndings)
            throw new ArgumentException("正反例的文字换行设置与当前试用不同，请调整扫描页设置后重新打开词表。");
        if (copy.InterpretationKey != interpretationKey)
            throw new ArgumentException("正反例所属条目或解释选项不同，未自动替换条件或采纳旧结果。");
    }

    // Include the whole frozen rule plus the explicit editor LIKE override. This
    // deliberately over-binds metadata rather than silently overlooking options.
    public static string InterpretationKey(RuleSet rule, bool changeLegacyLikeProfile, int? legacyLikeProfile,
        TextLineEndingMode lineEndings = TextLineEndingMode.All, bool changeLegacyDefaultNearGap = false, int? legacyDefaultNearGap = null,
        bool? normalizeQuotes = null, bool changeLegacyLineLength = false, int? legacyLineLength = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (!Enum.IsDefined(lineEndings) || !changeLegacyLikeProfile && legacyLikeProfile is not null ||
            !changeLegacyDefaultNearGap && legacyDefaultNearGap is not null ||
            changeLegacyDefaultNearGap && !NearConditionContract.IsValidLegacyDefault(legacyDefaultNearGap, false) ||
            !changeLegacyLineLength && legacyLineLength is not null ||
            changeLegacyLineLength && !LegacyWordPatternContract.IsValidLineLength(legacyLineLength)) throw Invalid();
        var json = changeLegacyLineLength ? JsonSerializer.SerializeToUtf8Bytes(new { domain = "FileSearch.RuleExamples.v5",
            rule, changeLegacyLikeProfile, legacyLikeProfile, lineEndings, changeLegacyDefaultNearGap, legacyDefaultNearGap, normalizeQuotes, legacyLineLength }, Protocol.Json) :
            normalizeQuotes is not null ? JsonSerializer.SerializeToUtf8Bytes(new { domain = "FileSearch.RuleExamples.v4",
            rule, changeLegacyLikeProfile, legacyLikeProfile, lineEndings, changeLegacyDefaultNearGap, legacyDefaultNearGap, normalizeQuotes }, Protocol.Json) :
            changeLegacyDefaultNearGap ? JsonSerializer.SerializeToUtf8Bytes(new { domain = "FileSearch.RuleExamples.v3",
            rule, changeLegacyLikeProfile, legacyLikeProfile, lineEndings, legacyDefaultNearGap }, Protocol.Json) :
            lineEndings == TextLineEndingMode.All ? JsonSerializer.SerializeToUtf8Bytes(new { domain = "FileSearch.RuleExamples.v1",
            rule, changeLegacyLikeProfile, legacyLikeProfile }, Protocol.Json) :
            JsonSerializer.SerializeToUtf8Bytes(new { domain = "FileSearch.RuleExamples.v2",
                rule, changeLegacyLikeProfile, legacyLikeProfile, lineEndings }, Protocol.Json);
        return Convert.ToHexString(SHA256.HashData(json)).ToLowerInvariant();
    }

    private static bool Text(string? value, int maximum, bool singleLine) => value is not null && value.Length <= maximum &&
        !value.Contains('\0') && (!singleLine || value.IndexOfAny(['\r', '\n']) < 0) && PreviewLayoutContract.WellFormed(value);
    private static string String(JsonElement value, string name) => value.GetProperty(name).GetString() ?? throw Invalid();
    private static void Fields(JsonElement value, string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject()) if (!names.Contains(field.Name, StringComparer.Ordinal) || !seen.Add(field.Name)) throw Invalid();
        if (seen.Count != names.Length) throw Invalid();
    }
    private static ArgumentException Invalid() => new("正反例文件超限或字段无效；必须保留明确条目、解释身份和预期结果。");
}
