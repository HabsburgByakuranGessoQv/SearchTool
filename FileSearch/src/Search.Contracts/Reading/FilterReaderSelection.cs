using System.Text.Json.Serialization;

namespace Search.Contracts;

// Search intent only. It carries the exact selected modules, never a grant to
// execute them. The Host must independently approve them again for every read.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FilterReaderSelection(
    [property: JsonRequired] int Format, [property: JsonRequired] FilterModuleConfiguration[] Modules);

public static class FilterReaderSelectionContract
{
    public static bool Same(FilterReaderSelection? left, FilterReaderSelection? right)
    {
        var first = Copy(left); var second = Copy(right);
        if (first is null || second is null) return first is null && second is null;
        return first.Modules.SequenceEqual(second.Modules);
    }
    public static FilterReaderSelection? Copy(FilterReaderSelection? selection)
    {
        if (selection is null) return null;
        if (selection.Format != 1 || selection.Modules is not { Length: > 0 and <= 64 })
            throw new ArgumentException("IFilter搜索选择版本或数量无效。");
        var copy = selection with { Modules = selection.Modules.ToArray() };
        _ = FilterConfigurationContract.ReviewDigest(false, copy.Modules);
        return copy;
    }
    public static void ValidateScope(ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Copy(request.FilterReaders) is not { } selected) return;
        if (request.CompressedDocumentMode != CompressedDocumentReadMode.ExtractedText ||
            request.ResultScope is not null || request.SearchArchives || request.SearchMailAttachments ||
            request.DeferMatchCounts || request.ProcessingStrategy == SearchProcessingStrategy.Deferred ||
            request.Target != SearchTarget.Files || request.SelectedRules is null ||
            request.Content is null && !request.SelectedRules.Any(rule => rule is { NameOnly: false }) ||
            request.Content?.Type == ConditionType.FileHash ||
            request.SelectedRules.Any(rule => rule is null || rule.Condition is null || rule.Condition.Type == ConditionType.FileHash) ||
            selected.Modules.Any(module => DocumentReaderSelection.IsDisabled(request.DocumentReaders, module.Extension)))
            throw new ArgumentException("IFilter选择仅限普通本机文件的完整正文条件，不能与停用读取器、Deep/原始部件、容器、结果范围、摘要或按需扫描混用。");
    }
    public static void RequireAvailable(ScanRequest request)
    {
        ValidateScope(request);
        if (request.FilterReaders is not null) FilterConfigurationContract.RequireAvailable(true);
    }
    public static bool Matches(FilterModuleConfiguration module, FilterContentIdentity identity) =>
        string.Equals(module.Extension, identity.Extension, StringComparison.OrdinalIgnoreCase) &&
        module.FilterClass == identity.FilterClass && module.ModuleSha256 == identity.ModuleSha256 &&
        module.Architecture == identity.Architecture;
}
