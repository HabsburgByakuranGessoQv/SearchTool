using System.Text;
using Search.Contracts;

namespace Search.Client;

public static class WordListClient
{
    public static string DecodeImportCopy(byte[] bytes, WordListEncoding encoding)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0 || bytes.Length > RuleTextImportPreview.MaximumPastedCharacters * 4L + 4 || !Enum.IsDefined(encoding))
            throw new ArgumentException("词表为空、过大或编码无效。");
        try
        {
            var format = EditorFormat(bytes, encoding);
            var text = EditorCodec(format.CodePage).GetString(bytes, format.Preamble, bytes.Length - format.Preamble);
            if (text.Length is < 1 or > RuleTextImportPreview.MaximumPastedCharacters || text.Contains('\0') || !PreviewLayoutContract.WellFormed(text))
                throw new ArgumentException("词表为空、文字无效或过长，请先在原文件中处理后重新导入。");
            return text;
        }
        catch (DecoderFallbackException error) { throw new InvalidDataException("词表编码无法完整读取，请检查或选择正确编码。", error); }
    }
    public static async Task<RuleTextImportPreview> PreviewRuleTextImportAsync(this SearchClient client,
        RuleTextImportRequest request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        RuleTextInputGuard.Import(request);
        var preview = await client.CallAsync<RuleTextImportPreview>("previewRuleTextImport", request, token).ConfigureAwait(false);
        var result = ValidateImportPreview(preview, request.Kind, request.File?.Encoding ?? WordListEncoding.Utf8,
            request.Wildcards && !request.RegexOperands, request.RequireAll, request.NormalizeQuotes, request.RegexOperands,
            referenceCase: request.Kind == WordListKind.Content, legacyLineLength: request.LegacyLineLength,
            legacyDefaultNearGap: request.LegacyDefaultNearGap, legacyLikeProfile: request.LegacyLikeProfile,
            countMatchedRows: request.CountMatchedRows);
        token.ThrowIfCancellationRequested();
        return result;
    }

    public static async Task<RuleTextImportPreview> PreviewRuleTextMergeAsync(this SearchClient client, RuleTextMergeRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        token.ThrowIfCancellationRequested();
        // Use the same source order and settings for sending and response validation.
        request = RuleTextInputGuard.FreezeMerge(request);
        var countMatchedRows = request.Sources.Any(source => source.CountMatchedRows);
        if (countMatchedRows && (request.Kind != WordListKind.Content || request.Sources.Any(source => !source.CountMatchedRows)))
            throw new ArgumentException("计数方式不同的词表请分别保存，或先统一计数方式。");
        var likeProfiles = request.Sources.Select(source => source.LegacyLikeProfile).Where(profile => profile is not null).Distinct().ToArray();
        if (likeProfiles.Length > 1) throw new ArgumentException("这些词表的旧版相似方式不同，请分别保存。");
        if (System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(request, Protocol.Json).Length > Protocol.MaxFrameBytes - 4096)
            throw new ArgumentException("合并输入过大，请减少本次选择的词表数量。");
        var preview = await client.CallAsync<RuleTextImportPreview>("previewRuleTextMerge", request, token).ConfigureAwait(false);
        var result = ValidateImportPreview(preview, request.Kind, WordListEncoding.Utf8, request.Sources[0].Wildcards,
            request.RequireAll, normalizeQuotes: null, regexOperands: request.Sources[0].RegexOperands,
            referenceCase: request.Sources.Any(source => source.ReferenceCase), legacyLineLength: request.Sources[0].LegacyLineLength,
            legacyDefaultNearGap: request.Sources[0].LegacyDefaultNearGap, legacyLikeProfile: likeProfiles.FirstOrDefault(), countMatchedRows: countMatchedRows);
        token.ThrowIfCancellationRequested();
        return result;
    }

    public static async Task<(RuleTextEditorDocument Document, string Text)> OpenRuleTextEditorAsync(this SearchClient client,
        RuleTextEditorRequest request, RuleTextSource source, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var document = await client.CallAsync<RuleTextEditorDocument>("openRuleTextEditor", request, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (document, DecodeRuleTextEditor(document, request.Kind, source, token));
    }

    internal static string DecodeRuleTextEditor(RuleTextEditorDocument document, WordListKind kind, RuleTextSource source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (document.Kind != kind || !string.Equals(document.Sha256, source.Sha256, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(document.Encoding) || document.Encoding.Length > 32 ||
            document.CodePage is not (65001 or 1200 or 1201 or 12000 or 12001 or 54936) || document.Preamble is < 0 or > 4)
            throw new InvalidDataException("无法确认词表原文，请重新打开后再试。");
        try
        {
            var bytes = source.ReadBytes();
            if (document.Preamble >= bytes.Length) throw new ArgumentException();
            var expected = EditorFormat(bytes, source.Encoding);
            if (document.CodePage != expected.CodePage || document.Preamble != expected.Preamble ||
                !string.Equals(document.Encoding, expected.Label, StringComparison.Ordinal)) throw new ArgumentException();
            var codec = EditorCodec(document.CodePage);
            var text = codec.GetString(bytes, document.Preamble, bytes.Length - document.Preamble);
            token.ThrowIfCancellationRequested();
            return text;
        }
        catch (ArgumentException error) { throw new InvalidDataException("无法确认词表原文，请重新打开后再试。", error); }
    }

    public static async Task<RuleTextImportPreview> PreviewRuleTextEditAsync(this SearchClient client, RuleTextEditRequest request,
        RuleTextEditorDocument document, RuleTextSource source, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        request = RuleTextInputGuard.FreezeEdit(request);
        if (System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(request, Protocol.Json).Length > Protocol.MaxFrameBytes - 4096)
            throw new ArgumentException("修改内容过多，请分批保存。");
        var preview = await client.CallAsync<RuleTextImportPreview>("previewRuleTextEdit", request, token).ConfigureAwait(false);
        if (!string.Equals(preview.Encoding, document.Encoding, StringComparison.Ordinal)) throw InvalidImportPreview();
        var result = ValidateImportPreview(preview, request.Document.Kind, null, source.Wildcards, request.RequireAll ?? source.RequireAll,
            request.NormalizeQuotes ?? source.NormalizeQuotes, source.RegexOperands, source.ReferenceCase,
            request.ChangeLegacyLineLength ? request.LegacyLineLength : source.LegacyLineLength,
            request.ChangeLegacyDefaultNearGap ? request.LegacyDefaultNearGap : source.LegacyDefaultNearGap,
            request.ChangeLegacyLikeProfile ? request.LegacyLikeProfile : source.LegacyLikeProfile, request.CountMatchedRows ?? source.CountMatchedRows);
        token.ThrowIfCancellationRequested();
        return result;
    }

    public static async Task<RuleTextImportPreview> PreviewRuleTextSelectionAsync(this SearchClient client, RuleTextSelectionRequest request,
        RuleTextEditorDocument document, RuleTextSource source, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var frozen = RuleTextInputGuard.FreezeSelection(request);
        if (System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).Length > Protocol.MaxFrameBytes - 4096)
            throw new ArgumentException(frozen.Edit.DocumentBytes is null ? "勾选内容过多，请分批导出。" : "当前编辑内容过多，请分批保存后再导出。");
        var preview = await client.CallAsync<RuleTextImportPreview>("previewRuleTextSelection", frozen, token).ConfigureAwait(false);
        ValidateImportPreview(preview, frozen.Edit.Document.Kind, null, source.Wildcards, frozen.Edit.RequireAll ?? source.RequireAll,
            frozen.Edit.NormalizeQuotes ?? source.NormalizeQuotes, source.RegexOperands, source.ReferenceCase,
            frozen.Edit.ChangeLegacyLineLength ? frozen.Edit.LegacyLineLength : source.LegacyLineLength,
            frozen.Edit.ChangeLegacyDefaultNearGap ? frozen.Edit.LegacyDefaultNearGap : source.LegacyDefaultNearGap,
            frozen.Edit.ChangeLegacyLikeProfile ? frozen.Edit.LegacyLikeProfile : source.LegacyLikeProfile, frozen.Edit.CountMatchedRows ?? source.CountMatchedRows);
        if (preview.Encoding != document.Encoding || preview.Entries != frozen.Lines.Length ||
            !preview.Sample.Select(entry => entry.Line).SequenceEqual(frozen.Lines.Order().Take(4)))
            throw InvalidImportPreview();
        token.ThrowIfCancellationRequested();
        return preview;
    }

    public static async Task<RuleTextVisualPreview> PreviewRuleTextVisualAsync(this SearchClient client, RuleTextVisualRequest request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        request = RuleTextInputGuard.FreezeVisual(request);
        var preview = await client.CallAsync<RuleTextVisualPreview>("previewRuleTextVisual", request, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return ValidateVisualPreview(request, preview);
    }

    internal static RuleTextVisualPreview ValidateVisualPreview(RuleTextVisualRequest request, RuleTextVisualPreview preview)
    {
        if (preview is null) throw new InvalidDataException("无法读取可视条件，请保留原文后重试。");
        if (request.Expression is not null ? preview.Condition is null || preview.Expression is not null :
            preview.Condition is not null || preview.Expression is not { Length: >= 1 and <= 4096 })
            throw new InvalidDataException("无法读取可视条件，请保留原文后重试。");
        try
        {
            var checkedResponse = RuleTextInputGuard.FreezeVisual(request with { Expression = preview.Expression, Condition = preview.Condition });
            return preview with { Condition = checkedResponse.Condition };
        }
        catch (ArgumentException error)
        { throw new InvalidDataException("无法读取可视条件，请保留原文后重试。", error); }
    }

    public static async Task<RuleTextRowTrialResult> TrialRuleTextRowAsync(this SearchClient client, RuleTextRowTrialRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        request = RuleTextInputGuard.FreezeTrial(request);
        var trial = await client.CallAsync<RuleTextRowTrialResult>("trialRuleTextRow", request, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return ValidateRowTrial(request, trial);
    }

    internal static RuleTextRowTrialResult ValidateRowTrial(RuleTextRowTrialRequest request, RuleTextRowTrialResult trial)
    {
        if (trial is null || trial.Kind != request.Document.Kind || (trial.Name is not null) != (trial.Kind == WordListKind.Name) ||
            (trial.Body is not null) != (trial.Kind == WordListKind.Content) || trial.Results is null ||
            trial.Results.Length != (trial.TimedOut ? 0 : request.Samples.Length) || trial.Results.Any(result => !Enum.IsDefined(result)))
            throw new InvalidDataException("无法确认当前条目的试用结果，请重试。");
        try
        {
            if (trial.Name is { } name) ReferenceNameWordListContract.ValidateCondition(name);
            if (trial.Body is { } body)
            {
                if (body.BodyLines is { } lines && !lines.IsValid()) throw new ArgumentException("行范围无效。");
                var pending = new Stack<RuleCondition>();
                pending.Push(body);
                int? profile = null;
                var visited = 0;
                while (pending.TryPop(out var node))
                {
                    if (node is null || ++visited > 2048 || node.Children is null || node.Children.Length > 2048)
                        throw new ArgumentException("条件结构无效。");
                    if (node.Type == ConditionType.FuzzyText && node.FuzzyText?.LegacyLikeProfile is { } value)
                    {
                        if (profile is not null && profile != value) throw new ArgumentException("相似方式不一致。");
                        profile = value;
                    }
                    if (request.ChangeLegacyLineLength && node.Type == ConditionType.LegacyWordPattern &&
                        node.LegacyLineLength != request.LegacyLineLength)
                        throw new ArgumentException("长行设置不一致。");
                    foreach (var child in node.Children) pending.Push(child);
                }
                if (request.ChangeLegacyLikeProfile && profile is not null && profile != request.LegacyLikeProfile)
                    throw new ArgumentException("相似方式不一致。");
                ReferenceWordListContract.ValidateCondition(body with
                    { IncludeFileName = false, IncludeFolderPath = false, BodyLines = null, BodyLineByLine = false }, 1, profile);
            }
            return trial with { Results = trial.Results.ToArray() };
        }
        catch (ArgumentException error)
        { throw new InvalidDataException("无法确认当前条目的试用结果，请重试。", error); }
    }

    public static byte[] EncodeRuleTextDocument(RuleTextEditorDocument document, string text)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(text);
        if (document.Preamble is < 0 or > 4) throw new ArgumentException("词表编码信息无效，请重新打开编辑器。");
        if (text.Length > WordListContract.MaximumBytes) throw new ArgumentException("编辑后的词表过大，请减少文字后重试。");
        try
        {
            var codec = EditorCodec(document.CodePage);
            if (codec.GetByteCount(text) > WordListContract.MaximumBytes - document.Preamble)
                throw new ArgumentException("编辑后的词表过大，请减少文字后重试。");
            return codec.GetBytes(text);
        }
        catch (EncoderFallbackException error)
        { throw new ArgumentException("修改包含原编码无法保存的字符，请检查输入。", error); }
    }

    private static Encoding EditorCodec(int codePage) => codePage == 54936
        ? CodePagesEncodingProvider.Instance.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!
        : Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    internal static (int CodePage, int Preamble, string Label) EditorFormat(byte[] bytes, WordListEncoding requested)
    {
        var span = bytes.AsSpan();
        if (span.StartsWith(new byte[] { 0xff, 0xfe, 0x00, 0x00 })) return (12000, 4, "UTF-32 LE");
        if (span.StartsWith(new byte[] { 0x00, 0x00, 0xfe, 0xff })) return (12001, 4, "UTF-32 BE");
        if (span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) return (65001, 3, "UTF-8");
        if (span.StartsWith(new byte[] { 0xff, 0xfe })) return (1200, 2, "UTF-16 LE");
        if (span.StartsWith(new byte[] { 0xfe, 0xff })) return (1201, 2, "UTF-16 BE");
        if (requested == WordListEncoding.Automatic)
        {
            try { _ = new UTF8Encoding(false, true).GetCharCount(bytes); return (65001, 0, "UTF-8"); }
            catch (DecoderFallbackException) { return (54936, 0, "GB18030"); }
        }
        return requested switch
        {
            WordListEncoding.Utf8 => (65001, 0, "UTF-8"),
            WordListEncoding.Utf16LittleEndian => (1200, 0, "UTF-16 LE"),
            WordListEncoding.Utf16BigEndian => (1201, 0, "UTF-16 BE"),
            WordListEncoding.Utf32LittleEndian => (12000, 0, "UTF-32 LE"),
            WordListEncoding.Utf32BigEndian => (12001, 0, "UTF-32 BE"),
            WordListEncoding.Chinese => (54936, 0, "GB18030"),
            _ => throw new ArgumentException("词表编码无效。")
        };
    }

    internal static RuleTextImportPreview ValidateImportPreview(RuleTextImportPreview preview, WordListKind kind,
        WordListEncoding? encoding, bool wildcards, bool requireAll, bool? normalizeQuotes, bool regexOperands, bool referenceCase,
        int? legacyLineLength, int? legacyDefaultNearGap, int? legacyLikeProfile, bool countMatchedRows)
    {
        if (preview.Kind != kind || preview.Entries is < 1 or > 4096 || string.IsNullOrEmpty(preview.Encoding) ||
            preview.Sample is null || preview.Sample.Length != Math.Min(4, preview.Entries) ||
            preview.Sample.Any(row => row is null || row.Line < 1 || string.IsNullOrEmpty(row.Text) || row.Text.Length > 4096 ||
                !PreviewLayoutContract.WellFormed(row.Text)) ||
            preview.Issues is null || preview.Issues.Length > preview.Entries ||
            preview.Issues.Any(issue => issue is null || !issue.ValidLocation() || issue.Line < 0 || string.IsNullOrWhiteSpace(issue.Reason) ||
                issue.Reason.Length > 512 || !PreviewLayoutContract.WellFormed(issue.Reason)))
            throw InvalidImportPreview();
        for (var index = 1; index < preview.Sample.Length; index++)
            if (preview.Sample[index].Line <= preview.Sample[index - 1].Line) throw InvalidImportPreview();
        for (var index = 0; index < preview.Issues.Length; index++)
            if (preview.Issues[index].Line == 0 && preview.Issues.Length != 1 ||
                index > 0 && preview.Issues[index].Line <= preview.Issues[index - 1].Line) throw InvalidImportPreview();
        if (preview.Issues.Length == 0)
        {
            if (preview.Source is not { } source || (preview.Kind == WordListKind.Name) != (preview.NameCondition is not null) ||
                (preview.Kind == WordListKind.Content) != (preview.BodyCondition is not null) ||
                encoding is { } expected && source.Encoding != expected || source.Wildcards != wildcards || source.RequireAll != requireAll ||
                source.RegexOperands != regexOperands || source.ReferenceCase != referenceCase || source.LegacyLineLength != legacyLineLength ||
                source.LegacyDefaultNearGap != legacyDefaultNearGap || source.LegacyLikeProfile != legacyLikeProfile ||
                source.CountMatchedRows != countMatchedRows || countMatchedRows && kind != WordListKind.Content ||
                kind == WordListKind.Content && (preview.BodyCondition!.Type == ConditionType.LegacyMatchedRows) != countMatchedRows ||
                normalizeQuotes is { } quotes && source.NormalizeQuotes != quotes) throw InvalidImportPreview();
            try
            {
                _ = source.ReadBytes();
                if (preview.NameCondition is { } name)
                    ReferenceNameWordListContract.ValidateCondition(name, wildcards);
                if (preview.BodyCondition is { } body)
                {
                    ReferenceWordListContract.ValidateCondition(body, preview.Entries, legacyLikeProfile, countMatchedRows,
                        wildcards, legacyLineLength, referenceCase);
                    _ = LegacyRowCounting.Copy(body);
                    if (countMatchedRows && (body.Children.Length != preview.Entries || body.RequireAll != requireAll))
                        throw new ArgumentException("词表行数或关系与请求不一致。");
                }
            }
            catch (ArgumentException error) { throw new InvalidDataException(InvalidImportPreview().Message, error); }
        }
        else if (preview.Source is not null || preview.NameCondition is not null || preview.BodyCondition is not null) throw InvalidImportPreview();
        return preview;
    }

    private static InvalidDataException InvalidImportPreview() => new("无法确认词表导入预览，请重新检查。");

    public static async Task<RuleTextExportPart[]> PreviewRuleTextExportAsync(this SearchClient client, RuleSet rule, string expectedToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(rule);
        if (!rule.NameOnly && rule.Condition is null) throw new ArgumentException("正文条件无效，无法导出词表。", nameof(rule));
        RuleSaveContract.ValidateHash(expectedToken);
        var parts = await client.CallAsync<RuleTextExportPart[]>("previewRuleTextExport", new RuleTextExportRequest(rule.Id, expectedToken), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var expected = new List<WordListKind>(2);
        if (rule.NameCondition is not null) expected.Add(WordListKind.Name);
        if (!rule.NameOnly) expected.Add(WordListKind.Content);
        if (parts is null || parts.Any(part => part is null) || !parts.Select(part => part.Kind).SequenceEqual(expected)) throw InvalidExportPreview();
        foreach (var part in parts)
        {
            var source = part.Kind == WordListKind.Name ? rule.NameTextSource : rule.BodyTextSource;
            if (part.Reason is not null)
            {
                if (string.IsNullOrWhiteSpace(part.Reason) || part.Reason.Length > 256 || part.Sha256 is not null ||
                    part.Encoding is not null || part.Entries != 0 || part.Sample is not { Length: 0 } || part.GeneratedSource is not null) throw InvalidExportPreview();
            }
            else if (!string.Equals((source ?? part.GeneratedSource)?.Sha256, part.Sha256, StringComparison.OrdinalIgnoreCase) ||
                part.Encoding is not ("UTF-8" or "UTF-16 LE" or "UTF-16 BE" or "UTF-32 LE" or "UTF-32 BE" or "GB18030") ||
                part.Entries is < 1 or > 4096 || part.Sample is null || part.Sample.Length != Math.Min(4, part.Entries) ||
                part.Sample.Any(line => string.IsNullOrEmpty(line) || line.Length > 4096 || !PreviewLayoutContract.WellFormed(line))) throw InvalidExportPreview();
            else if (source is not null && part.GeneratedSource is not null || source is null && !ValidGeneratedExport(part,
                part.Kind == WordListKind.Content ? rule.Condition : null, cancellationToken))
                throw InvalidExportPreview();
        }
        cancellationToken.ThrowIfCancellationRequested();
        return parts;
    }

    private static InvalidDataException InvalidExportPreview() => new("无法确认词表导出预览，请重新打开后重试。");

    internal static bool ValidGeneratedExport(RuleTextExportPart part, RuleCondition? expectedBody = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = part.GeneratedSource;
        if (source is null || part.Kind is not (WordListKind.Name or WordListKind.Content) || source.Encoding != WordListEncoding.Utf8 || source.NormalizeQuotes ||
            source.RegexOperands || source.ReferenceCase != (part.Kind == WordListKind.Content) ||
            !LegacyWordPatternContract.IsValidLineLength(source.LegacyLineLength) ||
            source.LegacyLineLength is not null && (part.Kind != WordListKind.Content || !source.Wildcards) ||
            source.LegacyDefaultNearGap is not null ||
            source.LegacyLikeProfile is { } profile && (part.Kind != WordListKind.Content || profile is < 0 or > 2) ||
            part.Encoding != "UTF-8" || part.Sample is null || part.Sample.Any(line => line is not { Length: > 0 and <= 4096 } ||
                !PreviewLayoutContract.WellFormed(line) || line.IndexOfAny(['\r', '\n', '\0']) >= 0))
            return false;
        try
        {
            var bytes = source.ReadBytes();
            cancellationToken.ThrowIfCancellationRequested();
            if (!source.CountMatchedRows)
            {
                if (expectedBody?.Type == ConditionType.LegacyMatchedRows ||
                    expectedBody is not null && !GeneratedBodyOptionsMatch(source, expectedBody, cancellationToken)) return false;
                if (part.Entries == 1 && part.Sample.Length == 1 && !source.RequireAll)
                {
                    var expected = new byte[] { 0xef, 0xbb, 0xbf }.Concat(System.Text.Encoding.UTF8.GetBytes(part.Sample[0] + "\r\n")).ToArray();
                    return bytes.AsSpan().SequenceEqual(expected);
                }
                if (part.Kind != WordListKind.Content || expectedBody is not { Type: ConditionType.All or ConditionType.Any } ||
                    source.RequireAll != (expectedBody.Type == ConditionType.All) || part.Entries != expectedBody.Children.Length ||
                    part.Sample.Length != Math.Min(4, part.Entries) || !LegacyFuzzyBudget.Exceeded147(expectedBody) ||
                    LegacyFuzzyBudget.ExceededExpanded(expectedBody) || bytes.Length < 5 ||
                    !bytes.AsSpan(0, 3).SequenceEqual(new byte[] { 0xef, 0xbb, 0xbf })) return false;
                var multiline = new System.Text.UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3);
                if (!multiline.EndsWith("\r\n", StringComparison.Ordinal)) return false;
                var multilinePosition = 0; var lineCount = 0;
                while (multilinePosition < multiline.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var end = multiline.IndexOf("\r\n", multilinePosition, StringComparison.Ordinal);
                    if (end < 0 || ++lineCount > part.Entries) return false;
                    var line = multiline[multilinePosition..end];
                    if (line.Length is < 1 or > 4096 || line.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
                        !PreviewLayoutContract.WellFormed(line) || lineCount <= part.Sample.Length && line != part.Sample[lineCount - 1]) return false;
                    multilinePosition = end + 2;
                }
                return lineCount == part.Entries;
            }
            if (part.Kind != WordListKind.Content || expectedBody is null || source.RequireAll != expectedBody.RequireAll ||
                LegacyRowCounting.Copy(expectedBody) is not { } rows || part.Entries != rows.Lines.Length ||
                part.Sample.Length != Math.Min(4, part.Entries) || bytes.Length < 5 ||
                !bytes.AsSpan(0, 3).SequenceEqual(new byte[] { 0xef, 0xbb, 0xbf }) ||
                !GeneratedBodyOptionsMatch(source, expectedBody, cancellationToken)) return false;
            var text = new System.Text.UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3);
            cancellationToken.ThrowIfCancellationRequested();
            if (!text.EndsWith("\r\n", StringComparison.Ordinal)) return false;
            var row = 0; var lineNumber = 0; var position = 0;
            while (position < text.Length)
            {
                if ((lineNumber & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var end = text.IndexOf("\r\n", position, StringComparison.Ordinal);
                if (end < 0) return false;
                lineNumber++;
                if (row >= rows.Lines.Length || rows.Lines[row] != lineNumber)
                { if (end != position) return false; position = end + 2; continue; }
                var line = text[position..end];
                if (line.Length is < 1 or > 4096 || line.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
                    !PreviewLayoutContract.WellFormed(line) || row < part.Sample.Length && line != part.Sample[row]) return false;
                row++;
                position = end + 2;
            }
            cancellationToken.ThrowIfCancellationRequested();
            return row == rows.Lines.Length && lineNumber == rows.Lines[^1];
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or FormatException) { return false; }
    }

    private static bool GeneratedBodyOptionsMatch(RuleTextSource source, RuleCondition condition, CancellationToken cancellationToken)
    {
        var profiles = new HashSet<int>();
        var lineLengths = new HashSet<int?>();
        var pending = new Stack<RuleCondition>();
        pending.Push(condition);
        var nodes = 0;
        while (pending.TryPop(out var node))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node is null || node.Children is null || ++nodes > 2048 || node.Children.Length > 2048 - nodes - pending.Count)
                return false;
            if (node.FuzzyText?.LegacyLikeProfile is { } profile) profiles.Add(profile);
            if (node.Type == ConditionType.LegacyWordPattern) lineLengths.Add(node.LegacyLineLength);
            foreach (var child in node.Children) pending.Push(child);
        }
        return profiles.Count <= 1 && lineLengths.Count <= 1 &&
            source.LegacyLikeProfile == (profiles.Count == 0 ? (int?)null : profiles.Single()) &&
            source.Wildcards == (lineLengths.Count == 1) &&
            source.LegacyLineLength == (lineLengths.Count == 0 ? null : lineLengths.Single());
    }

    public static async Task<ReferenceWordListConversion> PreviewReferenceWordListAsync(this SearchClient client,
        ReferenceWordListRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        var reference = WordListContract.CopyReference(request.Reference);
        var result = await client.CallAsync<ReferenceWordListConversion>(request.NormalizeQuotes ? "referenceWordsSmartQuotes" : "referenceWords", request with { Reference = reference }, cancellationToken).ConfigureAwait(false);
        try
        {
            ReferenceWordListContract.Validate(result, reference, request.LegacyLikeProfile, request.CountMatchedRows,
                request.Wildcards && !request.RegexOperands, request.LegacyLineLength, true);
            if ((result.OriginalBytes is not null) != (request.IncludeOriginalBytes && result.Condition is not null))
                throw new ArgumentException("词表原文读取状态与请求不一致。");
        }
        catch (ArgumentException error) { throw new InvalidDataException("词表转换结果无法确认，请重试。", error); }
        return result;
    }
    public static async Task<ReferenceNameWordListConversion> PreviewReferenceNameWordListAsync(this SearchClient client,
        ReferenceWordListRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        if (request.CountMatchedRows) throw new ArgumentException("按成立行计数只适用于正文词表。");
        var reference = WordListContract.CopyReference(request.Reference);
        var result = await client.CallAsync<ReferenceNameWordListConversion>(request.NormalizeQuotes ? "referenceNameSmartQuotes" : "referenceNameWords", request with { Reference = reference }, cancellationToken).ConfigureAwait(false);
        try
        {
            ReferenceNameWordListContract.Validate(result, reference, request.Wildcards);
            if ((result.OriginalBytes is not null) != (request.IncludeOriginalBytes && result.Condition is not null))
                throw new ArgumentException("词表原文读取状态与请求不一致。");
        }
        catch (ArgumentException error) { throw new InvalidDataException("名称词表转换结果无法确认，请重试。", error); }
        return result;
    }
    public static Task<WordListPreview> ReadWordListAsync(this SearchClient client, WordListPreviewRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reference = WordListContract.CopyReference(request.Reference);
        return client.CallAsync<WordListPreview>("wordList", request with { Reference = reference }, cancellationToken);
    }
}
