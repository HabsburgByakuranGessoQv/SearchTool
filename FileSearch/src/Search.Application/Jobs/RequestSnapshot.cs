using Search.Contracts;
using Search.Engine;

namespace Search.Application;

internal static class RequestSnapshot
{
    public static (ScanRequest Request, CompiledRuleMatcher? Matcher) Create(ScanRequest request, CancellationToken cancellationToken = default) => CreateCore(request, false, cancellationToken);

    internal static (ScanRequest Request, CompiledRuleMatcher? Matcher) CreateExpandedLegacy(ScanRequest request, CancellationToken cancellationToken = default) =>
        CreateCore(request, false, cancellationToken, allowExpandedLegacy: true);

    internal static ScanRequest PrepareTemplate(ScanRequest request, bool allowEmptyRoots = false) => CreateCore(request, true, default, allowEmptyRoots).Request;

    private static (ScanRequest Request, CompiledRuleMatcher? Matcher) CreateCore(ScanRequest request, bool template, CancellationToken cancellationToken,
        bool allowEmptyRoots = false, bool allowExpandedLegacy = true)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        ScanPathTextContract.ValidateRequest(request);
        if (request.ExpandCompoundTar && (!request.SearchArchives || request.ResultScope is not null))
            throw new ArgumentException("复合压缩包展开需要在普通位置扫描中启用压缩包查找。", nameof(request));
        if (template) LinkedScanSelectionContract.ValidateScope(request);
        else LinkedScanSelectionContract.RequireAvailable(request);
        if (template) DeepDocumentSearch.ValidateScope(request);
        else DeepDocumentSearch.RequireAvailable(request);
        if (template) FilterReaderSelectionContract.ValidateScope(request);
        else FilterReaderSelectionContract.RequireAvailable(request);
        if (template) ConverterReaderSelectionContract.ValidateScope(request);
        else ConverterReaderSelectionContract.RequireAvailable(request);
        if (!Enum.IsDefined(request.ProcessingStrategy)) throw new ArgumentException("扫描处理方式无效。", nameof(request));
        if (request.Roots is null || (request.ResultScope is null ? request.Roots.Length > ScanPathTextContract.MaximumRoots || request.Roots.Length < (template && allowEmptyRoots ? 0 : 1) : request.Roots.Length != 0) ||
            request.ExcludedRoots is null || request.ExcludedRoots.Length > 256 ||
            request.Extensions is null || request.Extensions.Length > 256)
            throw new ArgumentException("请选择有效位置，位置或类型数量不能过多。", nameof(request));
        if (request.ResultScope is not null) _ = ResultScopeContract.CopyReference(request.ResultScope);
        if (request.MinimumBytes < 0 || request.MaximumBytes < 0 || request.MinimumBytes > request.MaximumBytes ||
            request.NameContains?.Length > 1024 ||
            request.NameCondition is not null && !string.IsNullOrEmpty(request.NameContains) ||
            !Enum.IsDefined(request.NameScope) || !Enum.IsDefined(request.RuleRelation) || !Enum.IsDefined(request.Target))
            throw new ArgumentException("文件条件范围无效。", nameof(request));
        if (request.Target == SearchTarget.Folders && (request.Content is not null ||
            request.SelectedRules is not null && request.SelectedRules.Any(rule => rule is null || !rule.NameOnly) || request.MinimumBytes is not null ||
            request.MaximumBytes is not null || request.Extensions.Length > 0))
            throw new ArgumentException("仅查找文件夹时不能使用正文、文件大小或扩展名条件。", nameof(request));
        if (!FileDateRange.IsValid(request) ||
            !FileAttributeConditions.IsValid(request.RequiredAttributes, request.ExcludedAttributes))
            throw new ArgumentException("请检查日期和文件属性条件。", nameof(request));
        var copied = CopyCore(request, false, cancellationToken, allowExpandedLegacy);
        cancellationToken.ThrowIfCancellationRequested();
        if (copied.RequireContentAndAnyRule && (copied.RuleRelation != RuleRelation.Any || copied.Content is null ||
            copied.Content.Type == ConditionType.FileHash || copied.SelectedRules.Length == 0))
            throw new ArgumentException("请同时选择正文条件和至少一个规则集，或更换多组条件关系。");
        var hashMode = FileHashResolver.ValidateMode(copied, template);
        if (copied.NameCondition is not null)
        {
            if (template) NameConditions.ValidateTemplate(copied.NameCondition);
            else _ = NameConditions.Compile(copied.NameCondition, copied.MatchCase, copied.NameScope == FileNameScope.FullPath);
        }
        foreach (var rule in copied.SelectedRules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rule.NameCondition is not null)
            {
                if (template) NameConditions.ValidateTemplate(rule.NameCondition);
                else _ = NameConditions.Compile(rule.NameCondition, rule.NameMatchCase, rule.NameScope == FileNameScope.FullPath);
            }
        }
        RuleNameConditions.ValidateCombined(copied);
        copied = copied with
        {
            Roots = copied.Roots.Select(PathValue).Distinct(StringComparer.Ordinal).ToArray(),
            ExcludedRoots = copied.ExcludedRoots.Select(PathValue).Distinct(StringComparer.Ordinal).ToArray(),
            Extensions = copied.Extensions.Select(ExtensionValue).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
        var inputs = new List<ConditionInput>();
        var rootIndexes = new List<int>();
        if (!hashMode)
        {
            var root = 0;
            if (copied.Content is not null) AddInput(copied.Content, copied.ContentMatchCase ?? copied.MatchCase, root++);
            foreach (var rule in copied.SelectedRules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!rule.NameOnly) AddInput(rule.Condition, rule.MatchCase, root);
                root++;
            }
        }
        CompiledRuleMatcher? matcher = null;
        if (template)
        {
            if (inputs.Count != 0) _ = CompiledCondition.CompileMany(inputs, copied.RuleRelation == RuleRelation.All,
                openLineScratch: null, cancellationToken: cancellationToken, allowExpandedLegacy: allowExpandedLegacy);
        }
        else if (!hashMode && (inputs.Count != 0 || copied.SelectedRules.Length != 0))
            matcher = new(copied, inputs, rootIndexes.ToArray(), cancellationToken, allowExpandedLegacy: allowExpandedLegacy);
        cancellationToken.ThrowIfCancellationRequested();
        if (copied.IsRuleTrial && copied.Content is null && copied.SelectedRules.Length == 0)
            throw new ArgumentException("请添加要试用的查找条件。");
        return (copied, matcher);

        void AddInput(RuleCondition condition, bool matchCase, int root)
        {
            var engine = template ? RuleTemplates.ToValidationEngine(condition, allowExpandedLegacy)
                : condition.Type == ConditionType.LegacyMatchedRows ? LegacyBodyMatcher.DecisionCondition(condition, allowExpandedLegacy)
                : RuleTemplates.ToEngine(condition, allowExpandedLegacy);
            if (engine is not null)
            {
                inputs.Add(new(engine, matchCase, (Search.Engine.MatchSource)(int)MetadataMatchContract.Sources(condition)));
                rootIndexes.Add(root);
            }
        }
    }

    public static ScanRequest Copy(ScanRequest request) => CopyCore(request, false);

    internal static ScanRequest CopyForSubmission(ScanRequest request) => CopyCore(request, true);

    private static ScanRequest CopyCore(ScanRequest request, bool template, CancellationToken cancellationToken = default, bool allowExpandedLegacy = true)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(request.ProcessingStrategy)) throw new ArgumentException("扫描处理方式无效。", nameof(request));
        if (!Enum.IsDefined(request.TextEncoding)) throw new ArgumentException("文字编码无效，请重新选择。", nameof(request));
        if (!Enum.IsDefined(request.CompressedDocumentMode)) throw new ArgumentException("压缩文档读取方式无效，请重新选择。", nameof(request));
        DeepDocumentSearch.ValidateScope(request);
        LinkedScanSelectionContract.ValidateScope(request);
        FilterReaderSelectionContract.ValidateScope(request);
        ConverterReaderSelectionContract.ValidateScope(request);
        if (!Enum.IsDefined(request.TextLineEndings)) throw new ArgumentException("文字换行方式无效，请重新选择。", nameof(request));
        if (request.MatchContext is not null) _ = MatchContextOptions.Copy(request.MatchContext);
        if (request.NameCondition is not null && !string.IsNullOrEmpty(request.NameContains))
            throw new ArgumentException("请只使用一组名称条件。", nameof(request));
        var nodes = 0;
        var slots = 0;
        var characters = 0;
        var fuzzyLeaves = 0;
        var fuzzyScalars = 0;
        var expandedLegacy = allowExpandedLegacy ? new RuleTemplates.ExpandedLegacyBudget() : null;
        if (request.SelectedRules is null || request.SelectedRules.Length + (request.Content is null ? 0 : 1) > 64)
            throw new ArgumentException("同时使用的条件最多64组。");
        var content = request.Content is null ? null : RuleTemplates.Copy(template ? RuleTemplates.ToTemplate(request.Content, allowExpandedLegacy) : request.Content,
            1, ref nodes, ref slots, ref characters, ref fuzzyLeaves, ref fuzzyScalars, expandedLegacy);
        var rules = new RuleSet[request.SelectedRules.Length];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < rules.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rule = request.SelectedRules[index];
            if (rule is null || string.IsNullOrWhiteSpace(rule.Id) || rule.Id.Length > 128 || !ids.Add(rule.Id) ||
                string.IsNullOrWhiteSpace(rule.Name) || rule.Name.Length > 200)
                throw new ArgumentException("所选规则的名称或标识无效，请重新选择。");
            rules[index] = RuleTemplates.CopyRule(rule.ForExecution(), template, ref nodes, ref slots, ref characters, ref fuzzyLeaves, ref fuzzyScalars, expandedLegacy);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return request with
        {
            Roots = request.Roots?.ToArray() ?? throw new ArgumentException("位置无效。"),
            LinkedScan = request.LinkedScan is null ? null : LinkedScanSelectionContract.Copy(request.LinkedScan),
            DocumentReaders = DocumentReaderSelection.Copy(request.DocumentReaders),
            FilterReaders = FilterReaderSelectionContract.Copy(request.FilterReaders),
            ConverterReaders = ConverterReaderSelectionContract.Copy(request.ConverterReaders),
            ResultScope = request.ResultScope is null ? null : ResultScopeContract.CopyReference(request.ResultScope),
            ExcludedRoots = request.ExcludedRoots?.ToArray() ?? throw new ArgumentException("排除位置无效。"),
            FolderFilter = FolderPathFilterContract.Copy(request.FolderFilter),
            Extensions = request.Extensions?.ToArray() ?? throw new ArgumentException("文件类型无效。"),
            Content = content, SelectedRules = rules, Execution = ScanExecutionContract.Copy(request.Execution),
            MatchContext = request.MatchContext is null ? null : MatchContextOptions.Copy(request.MatchContext),
            NameCondition = request.NameCondition is null ? null : template ? NameConditions.ToTemplate(request.NameCondition)
                : NameConditions.Copy(request.NameCondition)
        };
    }

    private static string PathValue(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Length > 32767) throw new ArgumentException("位置过长。");
        var spelling = path.Replace('/', '\\');
        if (spelling.StartsWith(@"\\", StringComparison.Ordinal) ||
            spelling.StartsWith(@"\??\", StringComparison.Ordinal) ||
            spelling.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择本机磁盘中的文件或文件夹。", nameof(path));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("请选择本机磁盘中的文件或文件夹。", nameof(path));
        return full;
    }

    private static string ExtensionValue(string extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        var value = extension.Trim();
        if (value.StartsWith("*.", StringComparison.Ordinal)) value = value[1..];
        if (value.Length > 128 || value.IndexOfAny(['*', '?', '/', '\\', ':']) >= 0)
            throw new ArgumentException("文件类型无效。");
        if (value.Length == 0 || value == ".") return "";
        return (value.StartsWith('.') ? value : "." + value).ToLowerInvariant();
    }
}
