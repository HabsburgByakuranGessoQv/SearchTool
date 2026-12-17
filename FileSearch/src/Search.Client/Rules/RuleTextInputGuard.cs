using Search.Contracts;

namespace Search.Client;

// Validate request boundaries before JSON can change or transmit invalid input.
internal static class RuleTextInputGuard
{
    internal static void Import(RuleTextImportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Kind) || (request.File is null) == (request.Text is null))
            throw new ArgumentException("请为每一项选择一个文件或输入一份词表文字。");
        if (request.Text is { } text && (text.Length is < 1 or > RuleTextImportPreview.MaximumPastedCharacters))
            throw new ArgumentException("词表文字为空或过长，请检查后分批导入。");
        Text(request.Text);
        if (request.File is { } file) { Text(file.Path); Text(file.PreviewSha256); }
    }

    internal static void Edit(RuleTextEditRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Document(request.Document);
        NearOverride(request.Document.Kind, request.ChangeLegacyDefaultNearGap, request.LegacyDefaultNearGap);
        LineLengthOverride(request.Document.Kind, request.ChangeLegacyLineLength, request.LegacyLineLength);
        if (request.Replacements is { Length: > WordListContract.MaximumContentEntries })
            throw new ArgumentException("词表修改过多，请分批处理。");
        if (request.DocumentBytes is { Length: > WordListContract.MaximumBytes })
            throw new ArgumentException("当前编辑内容过多，请分批保存。");
        if (request.Replacements is not null)
            foreach (var entry in request.Replacements) if (entry is not null) Text(entry.Text);
    }

    internal static RuleTextEditRequest FreezeEdit(RuleTextEditRequest request)
    {
        Edit(request);
        var frozen = request with
        {
            Replacements = request.Replacements?.ToArray()!,
            DocumentBytes = request.DocumentBytes?.ToArray()
        };
        Edit(frozen);
        return frozen;
    }

    internal static void Selection(RuleTextSelectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Edit(request.Edit);
        if (request.Lines is not { Length: >= 1 and <= WordListContract.MaximumContentEntries } ||
            request.Lines.Any(line => line < 1) || request.Lines.Distinct().Count() != request.Lines.Length)
            throw new ArgumentException("请选择不重复的有效词表条目。");
        var selected = request.Lines.ToHashSet();
        var replacements = request.Edit.Replacements;
        if (replacements is null || replacements.Length > selected.Count ||
            request.Edit.DocumentBytes is not null && replacements.Length != 0)
            throw new ArgumentException("所选条目的修改无效，请重新检查。");
        var edited = new HashSet<int>();
        foreach (var replacement in replacements)
            if (replacement is null || !selected.Contains(replacement.Line) || !edited.Add(replacement.Line))
                throw new ArgumentException("所选条目已变化，请重新勾选。");
    }

    internal static RuleTextSelectionRequest FreezeSelection(RuleTextSelectionRequest request)
    {
        Selection(request);
        var edit = FreezeEdit(request.Edit);
        var frozen = request with { Edit = edit, Lines = request.Lines.ToArray() };
        Selection(frozen);
        return frozen;
    }

    internal static RuleTextMergeRequest FreezeMerge(RuleTextMergeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Sources is not { Length: >= 2 and <= RuleTextMergeRequest.MaximumSources })
            throw new ArgumentException("请选择两份以上已检查的同用途词表。");
        var frozen = request with { Sources = request.Sources.ToArray() };
        if (frozen.Sources.Any(source => source is null))
            throw new ArgumentException("请选择两份以上已检查的同用途词表。");
        return frozen;
    }

    internal static void Visual(RuleTextVisualRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Document(request.Document);
        NearOverride(request.Document.Kind, request.ChangeLegacyDefaultNearGap, request.LegacyDefaultNearGap);
        LineLengthOverride(request.Document.Kind, request.ChangeLegacyLineLength, request.LegacyLineLength);
        Text(request.Expression);
        var nodes = 0;
        if (request.Condition is not null) Visit(request.Condition, 1);
        void Visit(RuleTextVisualNode node, int depth)
        {
            if (node is null || node.Text is null || node.Text.Length > 4096 || !Enum.IsDefined(node.Kind) || depth > RuleTextVisualNode.MaximumDepth || ++nodes > RuleTextVisualNode.MaximumNodes ||
                node.Children is null || node.Children.Length > RuleTextVisualNode.MaximumNodes ||
                node.NameParts is { Length: > 64 } || node.VisualPattern is { Parts: null } ||
                node.VisualPattern?.Parts is { Length: > VisualPatternContract.MaximumParts })
                throw new ArgumentException("可视条件无效或超过限制，请检查后重试。");
            Text(node.Text);
            if (node.NameParts is { } parts) foreach (var part in parts)
            { if (part is null || part.Text is null) throw new ArgumentException("可视条件无效，请检查后重试。"); Text(part.Text); }
            if (node.VisualPattern?.Parts is { } pattern) foreach (var part in pattern)
            { if (part is null || part.Text is null) throw new ArgumentException("可视条件无效，请检查后重试。"); Text(part.Text); }
            if (node.Near is { } near)
            { if (near.First is null || near.Second is null) throw new ArgumentException("可视条件无效，请检查后重试。"); Text(near.First); Text(near.Second); }
            foreach (var child in node.Children) Visit(child, depth + 1);
        }
    }

    internal static RuleTextVisualRequest FreezeVisual(RuleTextVisualRequest request)
    {
        Visual(request);
        var nodes = 0;
        var frozen = request with { Condition = request.Condition is null ? null : Copy(request.Condition, 1) };
        Visual(frozen);
        return frozen;

        RuleTextVisualNode Copy(RuleTextVisualNode node, int depth)
        {
            if (node is null || depth > RuleTextVisualNode.MaximumDepth || ++nodes > RuleTextVisualNode.MaximumNodes ||
                node.Children is null || node.Children.Length > RuleTextVisualNode.MaximumNodes ||
                node.NameParts is { Length: > 64 } || node.VisualPattern?.Parts is { Length: > VisualPatternContract.MaximumParts })
                throw new ArgumentException("可视条件已变化或超过限制，请重试。");
            return node with
            {
                Children = node.Children.Select(child => Copy(child, depth + 1)).ToArray(),
                NameParts = node.NameParts?.ToArray(),
                VisualPattern = node.VisualPattern is { } pattern ? pattern with { Parts = pattern.Parts?.ToArray()! } : null
            };
        }
    }

    internal static void Trial(RuleTextRowTrialRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Document(request.Document);
        NearOverride(request.Document.Kind, request.ChangeLegacyDefaultNearGap, request.LegacyDefaultNearGap);
        LineLengthOverride(request.Document.Kind, request.ChangeLegacyLineLength, request.LegacyLineLength);
        if (!Enum.IsDefined(request.TextLineEndings) ||
            request.Document.Kind == WordListKind.Name && request.TextLineEndings != TextLineEndingMode.All)
            throw new ArgumentException("试用的文字换行方式无效。");
        Text(request.Expression);
        if (request.Samples is not { Length: <= 2 } || request.Samples.Any(sample => sample is null))
            throw new ArgumentException("试用样本无效或过多。");
        foreach (var sample in request.Samples)
        { Text(sample.Text); Text(sample.FileName); Text(sample.Folder); }
    }

    internal static RuleTextRowTrialRequest FreezeTrial(RuleTextRowTrialRequest request)
    {
        Trial(request);
        var frozen = request with { Samples = request.Samples.ToArray() };
        Trial(frozen);
        return frozen;
    }

    private static void Document(RuleTextEditorRequest? document)
    {
        if (document is null) throw new ArgumentException("词表位置无效，请重新打开。");
        Text(document.RuleId); Text(document.ExpectedToken);
    }

    private static void NearOverride(WordListKind kind, bool change, int? gap)
    {
        if (!change && gap is not null || change && (kind != WordListKind.Content || !NearConditionContract.IsValidLegacyDefault(gap, false)))
            throw new ArgumentException("旧词距设置无效，请重新选择。");
    }

    private static void LineLengthOverride(WordListKind kind, bool change, int? length)
    {
        if (!change && length is not null || change && (kind != WordListKind.Content || !LegacyWordPatternContract.IsValidLineLength(length)))
            throw new ArgumentException("旧词表长行设置无效，请重新选择。");
    }

    private static void Text(string? value)
    {
        if (value is not null && !PreviewLayoutContract.WellFormed(value))
            throw new ArgumentException("文字包含不完整的字符，请重新输入。");
    }
}
