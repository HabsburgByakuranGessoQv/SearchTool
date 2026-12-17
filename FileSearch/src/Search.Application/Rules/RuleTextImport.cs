using System.Security.Cryptography;
using System.Text;
using Search.Contracts;

namespace Search.Application;

public static class RuleTextImport
{
    private static readonly UTF8Encoding PasteEncoding = new(true, true);

    public static Task<RuleTextImportPreview> PreviewAsync(IWordListReader reader, RuleTextImportRequest request, CancellationToken token) =>
        PreviewCoreAsync(reader, request, token, allowExpandedLegacy: true);

    internal static Task<RuleTextImportPreview> PreviewExpandedLegacyAsync(IWordListReader reader, RuleTextImportRequest request, CancellationToken token) =>
        PreviewCoreAsync(reader, request, token, allowExpandedLegacy: true);

    private static async Task<RuleTextImportPreview> PreviewCoreAsync(IWordListReader reader, RuleTextImportRequest request, CancellationToken token,
        bool allowExpandedLegacy)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Kind) || (request.File is null) == (request.Text is null))
            throw new ArgumentException("请为每一项选择一个文件或输入一份词表文字。");
        if (request.CountMatchedRows && request.Kind != WordListKind.Content)
            throw new ArgumentException("按成立行计数只适用于正文词表。");
        if (request.RegexOperands && request.Kind != WordListKind.Content)
            throw new ArgumentException("旧版样式组合只适用于正文词表。");
        if (!LegacyWordPatternContract.IsValidLineLength(request.LegacyLineLength) ||
            request.LegacyLineLength is not null && (request.Kind != WordListKind.Content || !request.Wildcards || request.RegexOperands))
            throw new ArgumentException("旧版长行设置只适用于启用了可变文字的正文词表。");
        if (!NearConditionContract.IsValidLegacyDefault(request.LegacyDefaultNearGap, request.RegexOperands) ||
            request.LegacyDefaultNearGap is not null && request.Kind != WordListKind.Content)
            throw new ArgumentException("旧词距须为 0 至 32768，仅适用于普通正文词表。");
        if (request.LegacyLikeProfile is not null && (request.LegacyLikeProfile is < 0 or > 2 || request.RegexOperands || request.Kind != WordListKind.Content))
            throw new ArgumentException("请确认正文词表的旧版相似方式。");

        byte[] bytes;
        WordListEntry[] entries;
        string encoding;
        string sha256;
        WordListEncoding requestedEncoding;
        if (request.File is { } file)
        {
            var reference = WordListContract.CopyReference(file);
            var loaded = await WordListResolver.ReadReferenceAsync(reader, reference, true, token).ConfigureAwait(false);
            bytes = loaded.OriginalBytes!;
            entries = loaded.Entries;
            encoding = loaded.Source.Encoding;
            sha256 = loaded.Source.Sha256;
            requestedEncoding = reference.Encoding;
        }
        else
        {
            var text = request.Text!;
            if (text.Length is < 1 or > RuleTextImportPreview.MaximumPastedCharacters || !PreviewLayoutContract.WellFormed(text))
                throw new ArgumentException("请检查粘贴的文字，文字过长时可拆成几份导入。");
            bytes = EncodeText(text);
            requestedEncoding = WordListEncoding.Utf8;
            (entries, encoding) = WordListText.Read(bytes, requestedEncoding, WordListKind.Content, token);
            sha256 = Convert.ToHexString(SHA256.HashData(bytes));
        }

        var preview = Compile(request.Kind, bytes, sha256, entries, encoding, requestedEncoding,
            request.Wildcards && !request.RegexOperands, request.RequireAll, request.NormalizeQuotes,
            request.RegexOperands, request.Kind == WordListKind.Content, request.LegacyLineLength, request.LegacyDefaultNearGap,
            request.LegacyLikeProfile, request.CountMatchedRows, token, allowExpandedLegacy, request.IncludeDiagnostics, request.IncludeLineMeanings);
        if (!request.IncludeDiagnostics || preview.Issues.Length == 0) return preview;
        return preview with
        {
            DiagnosticSha256 = sha256,
            Issues = RuleTextSuggestions.ForRejectedEntries(request, preview.Issues, entries, allowExpandedLegacy, token)
        };
    }

    public static RuleTextImportPreview Merge(RuleTextMergeRequest request, CancellationToken token) =>
        MergeCore(request, token, allowExpandedLegacy: true);

    internal static RuleTextImportPreview MergeExpandedLegacy(RuleTextMergeRequest request, CancellationToken token) =>
        MergeCore(request, token, allowExpandedLegacy: true);

    private static RuleTextImportPreview MergeCore(RuleTextMergeRequest request, CancellationToken token, bool allowExpandedLegacy)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Kind) || request.Sources is not { Length: >= 2 and <= RuleTextMergeRequest.MaximumSources } ||
            request.Sources.Any(source => source is null)) throw new ArgumentException("请选择两份以上已检查的同用途词表。");
        var countMatchedRows = request.Sources.Any(source => source.CountMatchedRows);
        if (countMatchedRows && (request.Kind != WordListKind.Content || request.Sources.Any(source => !source.CountMatchedRows)))
            throw new ArgumentException("计数方式不同的词表请分别保存，或先统一计数方式。");
        var wildcards = request.Sources[0].Wildcards;
        var regexOperands = request.Sources[0].RegexOperands;
        var referenceCase = request.Sources.Any(source => source.ReferenceCase);
        var legacyLineLength = request.Sources[0].LegacyLineLength;
        var legacyDefaultNearGap = request.Sources[0].LegacyDefaultNearGap;
        var likeProfiles = request.Sources.Select(source => source.LegacyLikeProfile).Where(profile => profile is not null).Distinct().ToArray();
        if (likeProfiles.Length > 1) throw new ArgumentException("这些词表的旧版相似方式不同，请分别保存。");
        var legacyLikeProfile = likeProfiles.FirstOrDefault();
        if (request.Sources.Any(source => source.LegacyLineLength != legacyLineLength))
            throw new ArgumentException("这些词表的长行设置不同，请分别保存。");
        if (request.Sources.Any(source => source.LegacyDefaultNearGap != legacyDefaultNearGap))
            throw new ArgumentException("这些词表的旧词距设置不同，请分别保存。");
        if (request.Sources.Any(source => source.RegexOperands != regexOperands))
            throw new ArgumentException("这些词表的样式组合设置不同，请分别保存。");
        if ((regexOperands || referenceCase || legacyLineLength is not null || legacyDefaultNearGap is not null || legacyLikeProfile is not null) && request.Kind != WordListKind.Content)
            throw new ArgumentException("旧版样式组合、长行和词距设置只适用于正文词表。");
        if (request.Sources.Any(source => source.Wildcards != wildcards))
            throw new ArgumentException("这些词表的“可变文字”设置不同，请分别保存，或检查设置后再合并。");

        var documents = request.Sources.Select(source =>
            WordListText.ReadDocument(source.ReadBytes(), source.Encoding, WordListKind.Content, token)).ToArray();
        var grouped = documents.Select((document, index) => document.Entries.Length > 1 &&
            request.Sources[index].RequireAll != request.RequireAll).ToArray();
        if (countMatchedRows && grouped.Any(value => value))
            throw new ArgumentException("这些词表的行匹配关系与选择的合并关系不同，请分别保存或调整关系。");
        var normalizeQuotes = !grouped.Any(value => value) && request.Sources.All(source => source.NormalizeQuotes);
        var text = new StringBuilder();
        var outputBytes = PasteEncoding.GetPreamble().Length;
        void AppendSpan(ReadOnlySpan<char> value)
        {
            token.ThrowIfCancellationRequested();
            var count = PasteEncoding.GetByteCount(value);
            if (count > WordListContract.MaximumBytes - outputBytes)
                throw new ArgumentException("合并后的词表过大，请减少本次词表数量。");
            text.Append(value);
            outputBytes += count;
        }
        void Append(string value) => AppendSpan(value.AsSpan());
        void AppendNormalized(string value)
        {
            var start = 0;
            var position = 0;
            while (position < value.Length)
            {
                token.ThrowIfCancellationRequested();
                var next = value.AsSpan(position).IndexOfAny('\r', '\n');
                if (next < 0) break;
                var end = position + next;
                if (value[end] == '\r' && end + 1 < value.Length && value[end + 1] == '\n')
                {
                    position = end + 2;
                    continue;
                }
                AppendSpan(value.AsSpan(start, end - start));
                Append("\r\n");
                start = end + 1;
                position = start;
            }
            AppendSpan(value.AsSpan(start));
        }
        for (var index = 0; index < documents.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var document = documents[index];
            var source = request.Sources[index];
            if (referenceCase && !source.ReferenceCase && !PreservesReferenceCase(source, document.Entries, token, allowExpandedLegacy))
                throw new ArgumentException($"第 {index + 1} 份词表使用以前的样式大小写规则，请分别保存。");
            if (legacyLikeProfile is not null && source.LegacyLikeProfile is null &&
                !PreservesLikeProfile(source, document.Entries, legacyLikeProfile.Value, token, allowExpandedLegacy))
                throw new ArgumentException($"无法确认第 {index + 1} 份词表在合并后相似条件含义一致，请分别保存。");
            var normalizeSource = source.NormalizeQuotes && !normalizeQuotes;
            if (text.Length > 0 && text[^1] is not ('\n' or '\r')) Append("\r\n");
            if (grouped[index])
            {
                var group = new StringBuilder();
                var separator = source.RequireAll ? " AND " : " OR ";
                foreach (var entry in document.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    var term = source.NormalizeQuotes ? ReferenceBooleanExpression.NormalizeReferenceQuotes(entry.Text) : entry.Text;
                    if (group.Length + (group.Length == 0 ? 0 : separator.Length) + term.Length + 2 > 4096)
                        throw new ArgumentException($"第 {index + 1} 份词表合并后需要超过 4,096 字符的一行才能保留原关系，请调整组合方式或分别保存。");
                    if (group.Length != 0) group.Append(separator);
                    group.Append('(').Append(term).Append(')');
                }
                var expression = group.ToString();
                if (!PreservesGroup(request.Kind, source, document.Entries, expression, token, allowExpandedLegacy))
                    throw new ArgumentException($"无法确认第 {index + 1} 份词表在合并后含义一致，请分别保存。");
                Append(expression); Append("\r\n");
            }
            else if (normalizeSource)
            {
                var start = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var relativeEnd = document.Text.AsSpan(start).IndexOfAny('\r', '\n');
                    var end = relativeEnd < 0 ? -1 : start + relativeEnd;
                    var line = end < 0 ? document.Text[start..] : document.Text[start..end];
                    var converted = ReferenceBooleanExpression.NormalizeReferenceQuotes(line);
                    if (converted.Length > WordListContract.MaximumBytes - text.Length)
                        throw new ArgumentException("合并后的词表过大，请减少本次词表数量。");
                    Append(converted);
                    if (end < 0) break;
                    if (text.Length > WordListContract.MaximumBytes - 2)
                        throw new ArgumentException("合并后的词表过大，请减少本次词表数量。");
                    Append("\r\n");
                    start = end + 1;
                    if (document.Text[end] == '\r' && start < document.Text.Length && document.Text[start] == '\n') start++;
                }
            }
            else AppendNormalized(document.Text);

            if (text.Length > WordListContract.MaximumBytes) throw new ArgumentException("合并后的词表过大，请减少本次词表数量。");
        }
        var bytes = EncodeNormalizedText(text.ToString());
        var (entries, encoding) = WordListText.Read(bytes, WordListEncoding.Utf8, WordListKind.Content, token);
        return Compile(request.Kind, bytes, Convert.ToHexString(SHA256.HashData(bytes)), entries, encoding, WordListEncoding.Utf8,
            wildcards, request.RequireAll, normalizeQuotes, regexOperands, referenceCase, legacyLineLength, legacyDefaultNearGap,
            legacyLikeProfile, countMatchedRows, token, allowExpandedLegacy);
    }

    public static RuleTextEditorDocument OpenEditor(WordListKind kind, RuleTextSource source, CancellationToken token)
    {
        var document = WordListText.ReadDocument(source.ReadBytes(), source.Encoding, WordListKind.Content, token);
        return new(kind, source.Sha256, document.Encoding, document.Codec.CodePage, document.Preamble);
    }

    public static RuleTextImportPreview EditLines(WordListKind kind, RuleTextSource source, WordListEntry[] replacements, CancellationToken token) =>
        CompileEdit(kind, source, WordListText.ReplaceLines(source.ReadBytes(), source.Encoding, replacements, token), token);

    public static RuleTextImportPreview EditDocument(WordListKind kind, RuleTextSource source, byte[] replacement, CancellationToken token) =>
        CompileEdit(kind, source, WordListText.ReplaceDocument(source.ReadBytes(), source.Encoding, replacement, token), token);

    public static RuleTextImportPreview PreviewEdit(RuleTextSource source, RuleTextEditRequest edit, CancellationToken token) =>
        PreviewEditCore(source, edit, token, allowExpandedLegacy: true);

    internal static RuleTextImportPreview PreviewExpandedLegacyEdit(RuleTextSource source, RuleTextEditRequest edit, CancellationToken token) =>
        PreviewEditCore(source, edit, token, allowExpandedLegacy: true);

    private static RuleTextImportPreview PreviewEditCore(RuleTextSource source, RuleTextEditRequest edit, CancellationToken token,
        bool allowExpandedLegacy)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(edit);
        token.ThrowIfCancellationRequested();
        if (edit.Document is null || !Enum.IsDefined(edit.Document.Kind) || edit.Replacements is null ||
            edit.DocumentBytes is not null && edit.Replacements.Length != 0)
            throw new ArgumentException("请提交全文或指定修改行。");
        if (edit.RequireAll is { } requireAll) source = source with { RequireAll = requireAll };
        if (edit.NormalizeQuotes is { } quotes) source = source with { NormalizeQuotes = quotes };
        source = ApplyLegacyLineLengthOption(edit.Document.Kind, source, edit.ChangeLegacyLineLength, edit.LegacyLineLength);
        source = ApplyLegacyLikeOption(edit.Document.Kind, ApplyCountingOption(edit.Document.Kind, source, edit.CountMatchedRows),
            edit.ChangeLegacyLikeProfile, edit.LegacyLikeProfile);
        source = ApplyLegacyNearOption(edit.Document.Kind, source, edit.ChangeLegacyDefaultNearGap, edit.LegacyDefaultNearGap);
        if (edit.DocumentBytes is null && edit.Replacements.Length == 0)
        {
            var unchanged = source.ReadBytes();
            var document = WordListText.ReadDocument(unchanged, source.Encoding, WordListKind.Content, token);
            return Compile(edit.Document.Kind, unchanged, source.Sha256, document.Entries, document.Encoding, source.Encoding,
                source.Wildcards, source.RequireAll, source.NormalizeQuotes, source.RegexOperands, source.ReferenceCase,
                source.LegacyLineLength, source.LegacyDefaultNearGap, source.LegacyLikeProfile, source.CountMatchedRows, token, allowExpandedLegacy);
        }
        var edited = edit.DocumentBytes is { } bytes ? WordListText.ReplaceDocument(source.ReadBytes(), source.Encoding, bytes, token)
            : WordListText.ReplaceLines(source.ReadBytes(), source.Encoding, edit.Replacements, token);
        return CompileEdit(edit.Document.Kind, source, edited, token, allowExpandedLegacy);
    }

    public static RuleTextSource ApplyLegacyLikeOption(WordListKind kind, RuleTextSource source, bool change, int? profile)
    {
        if ((!change && profile is not null) || (change && (kind != WordListKind.Content || source.RegexOperands || profile is < 0 or > 2)))
            throw new ArgumentException("相似方式设置无效，请重新选择。");
        return change ? source with { LegacyLikeProfile = profile } : source;
    }

    public static RuleTextSource ApplyLegacyNearOption(WordListKind kind, RuleTextSource source, bool change, int? gap)
    {
        if ((!change && gap is not null) || (change && (kind != WordListKind.Content || source.RegexOperands ||
            !NearConditionContract.IsValidLegacyDefault(gap, source.RegexOperands))))
            throw new ArgumentException("旧词距设置无效，请重新选择。");
        return change ? source with { LegacyDefaultNearGap = gap } : source;
    }

    public static RuleTextSource ApplyLegacyLineLengthOption(WordListKind kind, RuleTextSource source, bool change, int? length)
    {
        if ((!change && length is not null) || (change && (kind != WordListKind.Content || !source.Wildcards || source.RegexOperands ||
            !LegacyWordPatternContract.IsValidLineLength(length))))
            throw new ArgumentException("旧词表长行设置无效，请重新选择。");
        return change ? source with { LegacyLineLength = length } : source;
    }

    private static RuleTextSource ApplyCountingOption(WordListKind kind, RuleTextSource source, bool? countMatchedRows)
    {
        if (countMatchedRows is not null && kind != WordListKind.Content)
            throw new ArgumentException("计数方式只适用于正文词表。");
        return countMatchedRows is { } enabled ? source with { CountMatchedRows = enabled } : source;
    }

    public static RuleTextImportPreview PreviewSelection(WordListKind kind, RuleTextSource source, RuleTextEditRequest edit,
        int[] lines, CancellationToken token) => PreviewSelectionCore(kind, source, edit, lines, token, allowExpandedLegacy: true);

    internal static RuleTextImportPreview PreviewExpandedLegacySelection(WordListKind kind, RuleTextSource source, RuleTextEditRequest edit,
        int[] lines, CancellationToken token) => PreviewSelectionCore(kind, source, edit, lines, token, allowExpandedLegacy: true);

    private static RuleTextImportPreview PreviewSelectionCore(WordListKind kind, RuleTextSource source, RuleTextEditRequest edit,
        int[] lines, CancellationToken token, bool allowExpandedLegacy)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(edit);
        if (!Enum.IsDefined(kind) || edit.Document is null || edit.Document.Kind != kind)
            throw new ArgumentException("所选条目的词表用途不一致，请重新打开词表后再试。");
        if (edit.RequireAll is { } requireAll) source = source with { RequireAll = requireAll };
        if (edit.NormalizeQuotes is { } quotes) source = source with { NormalizeQuotes = quotes };
        source = ApplyLegacyLineLengthOption(kind, source, edit.ChangeLegacyLineLength, edit.LegacyLineLength);
        source = ApplyLegacyLikeOption(kind, ApplyCountingOption(kind, source, edit.CountMatchedRows),
            edit.ChangeLegacyLikeProfile, edit.LegacyLikeProfile);
        source = ApplyLegacyNearOption(kind, source, edit.ChangeLegacyDefaultNearGap, edit.LegacyDefaultNearGap);
        if (lines is not { Length: >= 1 and <= WordListContract.MaximumContentEntries } || lines.Any(line => line < 1) ||
            edit.Replacements is null || edit.DocumentBytes is not null && edit.Replacements.Length > 0)
            throw new ArgumentException("请选择要导出的有效条目。");
        var scope = lines.ToHashSet();
        if (scope.Count != lines.Length || edit.Replacements.Length > lines.Length ||
            edit.Replacements.Any(entry => entry is null || !scope.Contains(entry.Line)))
            throw new ArgumentException("所选条目已变化，请重新勾选。");

        token.ThrowIfCancellationRequested();
        var original = source.ReadBytes();
        (byte[] Bytes, WordListEncoding Encoding, int Preamble)? edited = edit.DocumentBytes is { } text
            ? WordListText.ReplaceDocument(original, source.Encoding, text, token)
            : edit.Replacements.Length > 0 ? WordListText.ReplaceLines(original, source.Encoding, edit.Replacements, token) : null;
        var (bytes, entries, outputEntries, label, encoding) = WordListText.SelectLines(edited?.Bytes ?? original, edited?.Encoding ?? source.Encoding,
            edited?.Preamble, scope, token);
        // The selection preview labels refer to the old document, but executable row
        // identities must refer to the exact exported bytes, whose lines are renumbered.
        var executableEntries = source.CountMatchedRows ? outputEntries : entries;
        var result = Compile(kind, bytes, Convert.ToHexString(SHA256.HashData(bytes)), executableEntries, label, encoding,
            source.Wildcards, source.RequireAll, source.NormalizeQuotes, source.RegexOperands, source.ReferenceCase,
            source.LegacyLineLength, source.LegacyDefaultNearGap, source.LegacyLikeProfile, source.CountMatchedRows, token, allowExpandedLegacy);
        if (source.CountMatchedRows)
        {
            var linesByOutput = executableEntries.Select((entry, index) => (entry.Line, Original: entries[index].Line))
                .ToDictionary(entry => entry.Line, entry => entry.Original);
            result = result with { Sample = entries.Take(4).ToArray(), Issues = result.Issues.Select(issue => issue.Line == 0
                ? issue : issue with { Line = linesByOutput[issue.Line] }).ToArray() };
        }
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static RuleTextImportPreview CompileEdit(WordListKind kind, RuleTextSource source,
        (byte[] Bytes, WordListEncoding Encoding, int Preamble) edited, CancellationToken token, bool allowExpandedLegacy = true)
    {
        var (bytes, encoding, preamble) = edited;
        var document = WordListText.ReadDocument(bytes, encoding, WordListKind.Content, token);
        if (document.Preamble != preamble) throw new ArgumentException("修改后的开头与编码标记冲突，请检查第一行。");
        return Compile(kind, bytes, Convert.ToHexString(SHA256.HashData(bytes)), document.Entries, document.Encoding, encoding,
            source.Wildcards, source.RequireAll, source.NormalizeQuotes, source.RegexOperands, source.ReferenceCase,
            source.LegacyLineLength, source.LegacyDefaultNearGap, source.LegacyLikeProfile, source.CountMatchedRows, token, allowExpandedLegacy);
    }

    private static bool PreservesGroup(WordListKind kind, RuleTextSource source, WordListEntry[] entries,
        string groupedExpression, CancellationToken token, bool allowExpandedLegacy)
    {
        if (kind == WordListKind.Name)
        {
            var (original, _) = ReferenceNameWordListConverter.ConvertEntries(entries, source.Wildcards, source.RequireAll, source.NormalizeQuotes, token);
            return original is not null && RuleTextSource.NameKey(original) ==
                RuleTextSource.NameKey(ReferenceBooleanNameExpression.Convert(groupedExpression, source.Wildcards));
        }
        var (body, _) = ReferenceWordListConverter.ConvertEntries(entries, source, token, allowExpandedLegacy);
        return body is not null && RuleTextSource.BodyKey(body) == RuleTextSource.BodyKey(
            ReferenceBooleanExpression.Convert(groupedExpression, source.Wildcards, source.RegexOperands, source.ReferenceCase,
                source.LegacyLineLength, source.LegacyDefaultNearGap, source.LegacyLikeProfile, allowExpandedLegacy: allowExpandedLegacy));
    }

    private static bool PreservesReferenceCase(RuleTextSource source, WordListEntry[] entries, CancellationToken token, bool allowExpandedLegacy)
    {
        var (original, _) = ReferenceWordListConverter.ConvertEntries(entries, source, token, allowExpandedLegacy);
        var (updated, _) = ReferenceWordListConverter.ConvertEntries(entries, source with { ReferenceCase = true }, token, allowExpandedLegacy);
        return original is not null && updated is not null && RuleTextSource.BodyKey(original) == RuleTextSource.BodyKey(updated);
    }

    private static bool PreservesLikeProfile(RuleTextSource source, WordListEntry[] entries, int profile, CancellationToken token, bool allowExpandedLegacy)
    {
        var (original, _) = ReferenceWordListConverter.ConvertEntries(entries, source, token, allowExpandedLegacy);
        var (updated, _) = ReferenceWordListConverter.ConvertEntries(entries, source with { LegacyLikeProfile = profile }, token, allowExpandedLegacy);
        return original is not null && updated is not null && RuleTextSource.BodyKey(original) == RuleTextSource.BodyKey(updated);
    }

    private static RuleTextImportPreview Compile(WordListKind kind, byte[] bytes, string sha256, WordListEntry[] entries,
        string encoding, WordListEncoding requestedEncoding, bool wildcards, bool requireAll, bool normalizeQuotes,
        bool regexOperands, bool referenceCase, int? legacyLineLength, int? legacyDefaultNearGap, int? legacyLikeProfile,
        bool countMatchedRows, CancellationToken token, bool allowExpandedLegacy = true, bool includeDiagnostics = false, bool includeLineMeanings = false)
    {
        if (countMatchedRows && kind != WordListKind.Content)
            throw new ArgumentException("按成立行计数只适用于正文词表。");
        NameCondition? name = null;
        RuleCondition? body = null;
        ReferenceWordListIssue[] issues;
        var meanings = includeLineMeanings ? new List<WordListEntry>(entries.Length) : null;
        if (kind == WordListKind.Name)
            (name, issues) = ReferenceNameWordListConverter.ConvertEntries(entries, wildcards, requireAll, normalizeQuotes, token, includeDiagnostics, meanings);
        else
            (body, issues) = ReferenceWordListConverter.ConvertEntries(entries, wildcards, requireAll, normalizeQuotes, token,
                regexOperands, referenceCase, legacyLineLength, legacyDefaultNearGap, legacyLikeProfile, countMatchedRows, allowExpandedLegacy, includeDiagnostics, meanings);
        var source = issues.Length != 0 ? null : new RuleTextSource(Convert.ToBase64String(bytes), sha256, requestedEncoding,
            wildcards, requireAll, normalizeQuotes)
            { RegexOperands = regexOperands, ReferenceCase = referenceCase, LegacyLineLength = legacyLineLength,
                LegacyDefaultNearGap = legacyDefaultNearGap, LegacyLikeProfile = legacyLikeProfile, CountMatchedRows = countMatchedRows };
        return new(kind, encoding, entries.Length, entries.Take(4).ToArray(), source, name, body, issues)
            { LineMeanings = issues.Length == 0 ? meanings?.ToArray() : null };
    }

    private static string NormalizeLineEndings(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
        .Replace("\n", "\r\n", StringComparison.Ordinal);

    private static byte[] EncodeText(string text) => EncodeNormalizedText(NormalizeLineEndings(text));

    private static byte[] EncodeNormalizedText(string normalized)
    {
        var preamble = PasteEncoding.GetPreamble();
        var length = preamble.Length + PasteEncoding.GetByteCount(normalized);
        if (length > WordListContract.MaximumBytes) throw new ArgumentException("词表过大，请分批导入。");
        var bytes = new byte[length];
        preamble.CopyTo(bytes, 0);
        PasteEncoding.GetBytes(normalized.AsSpan(), bytes.AsSpan(preamble.Length));
        return bytes;
    }
}
