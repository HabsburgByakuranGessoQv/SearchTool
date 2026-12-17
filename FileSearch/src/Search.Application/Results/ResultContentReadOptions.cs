using Search.Contracts;

namespace Search.Application;

/// <summary>Reopen the recorded source instead of silently re-running the default converter.</summary>
public static class ResultContentReadOptions
{
    public static TextReadOptions From(ScanRequest request, ResultItem item)
    {
        ValidateSelection(request, item);
        return Select(TextReadOptions.From(request), item);
    }
    public static TextReadOptions Select(TextReadOptions options, ResultItem item)
    {
        SelectedContentSourceContract.Validate(item);
        if (item.LinkedSource is not null)
            throw new NotSupportedException("链接来源尚未接入当前授权的统一重开；不能按历史路径读取，请保留结果并等待该能力完成。");
        if (UnselectedContentSource.IsJoint(item.Provider))
            throw new NotSupportedException("双来源记录没有单一可重开来源，不能用正文代替整体证明；请查看保存的说明或重新扫描。");
        if (item.SelectedContentSource is null)
        {
            if (options.ExpectedFilter is not null) throw new InvalidDataException("不能把IFilter重开身份用于没有该来源的记录。");
            if (options.ExpectedConverter is not null) throw new InvalidDataException("不能把转换器重开身份用于其他记录。");
            return options; // exact old-record behavior
        }
        ValidateSelection(options, item);
        if (item.SelectedContentSource.Route == SelectedContentSourceContract.ConverterBody)
            return options with { ExpectedConverter = item.SelectedContentSource.Converter };
        if (options.ExpectedConverter is not null) throw new InvalidDataException("转换器重开身份与其他来源冲突。");
        if (item.SelectedContentSource.Route == SelectedContentSourceContract.FilterBody)
            return options with { ExpectedFilter = item.SelectedContentSource.Filter };
        if (options.ExpectedFilter is not null) throw new InvalidDataException("IFilter重开身份与原始部件记录冲突。");
        return options with { CompressedDocumentMode = CompressedDocumentReadMode.RawTextParts };
    }
    public static void ValidateSelection(ScanRequest request, ResultItem item)
    {
        FilterReaderSelectionContract.ValidateScope(request);
        ConverterReaderSelectionContract.ValidateScope(request);
        if (request.ConverterReaders is { } converters && item.Provider == "document:segments-v1" &&
            converters.Plans.Any(plan => string.Equals(plan.Extension, item.Extension, StringComparison.OrdinalIgnoreCase)) &&
            item.SelectedContentSource?.Converter is null)
            throw new InvalidDataException("明确选择的转换器不能保存默认或其他读取器结果。");
        if (item.SelectedContentSource?.Converter is { } converted && request.ConverterReaders is { } requestedConverters &&
            !requestedConverters.Plans.Any(plan => ConverterReaderSelectionContract.Matches(plan, converted)))
            throw new InvalidDataException("保存的转换器来源不在冻结选择中。");
        if (request.FilterReaders is { } requested && item.Provider == "document:segments-v1" &&
            requested.Modules.Any(module => string.Equals(module.Extension, item.Extension, StringComparison.OrdinalIgnoreCase)) &&
            item.SelectedContentSource?.Filter is null)
            throw new InvalidDataException("任务明确选择的IFilter类型不能保存默认转换器或原始部件的结果。");
        if (item.SelectedContentSource?.Filter is { } selected && request.FilterReaders is { } filters &&
            !filters.Modules.Any(module => FilterReaderSelectionContract.Matches(module, selected)))
            throw new InvalidDataException("保存的IFilter来源不在任务明确冻结的模块选择中。");
        if (item.SelectedContentSource?.Filter is not null && request.CompressedDocumentMode != CompressedDocumentReadMode.ExtractedText)
            throw new InvalidDataException("IFilter保存来源不能与Deep或原始部件模式混用。");
        ValidateSelection(TextReadOptions.From(request), item);
    }
    private static void ValidateSelection(TextReadOptions options, ResultItem item)
    {
        SelectedContentSourceContract.Validate(item);
        if (item.SelectedContentSource is null) return;
        if (options.ExpectedConverter is { } expectedConverter && expectedConverter != item.SelectedContentSource.Converter)
            throw new InvalidDataException("读取选项携带另一转换器来源身份。");
        if (item.SelectedContentSource.Converter is { } converter && options.ConverterReaders is { } requested &&
            !ConverterReaderSelectionContract.Copy(requested)!.Plans.Any(plan => ConverterReaderSelectionContract.Matches(plan, converter)))
            throw new InvalidDataException("转换器重开来源不在冻结搜索计划中。");
        if (item.SelectedContentSource.Converter is not null &&
            (options.CompressedDocumentMode != CompressedDocumentReadMode.ExtractedText || options.FilterReaders is not null || options.ExpectedFilter is not null))
            throw new InvalidDataException("保存的转换器来源不能混入其他读取路线。");
        if (options.ExpectedFilter is { } expected && expected != item.SelectedContentSource.Filter)
            throw new InvalidDataException("重开选项已有另一IFilter来源身份。");
        if (item.SelectedContentSource.Filter is { } filter && options.FilterReaders is { } selection &&
            !FilterReaderSelectionContract.Copy(selection)!.Modules.Any(module => FilterReaderSelectionContract.Matches(module, filter)))
            throw new InvalidDataException("重开来源不在冻结的IFilter模块选择中。");
        if (DocumentReaderSelection.IsDisabled(options.DocumentReaders, item.Extension))
            throw new InvalidDataException("保存的文字来源与任务停用的读取器冲突，未改用其他路线。");
        if (item.SelectedContentSource.Filter is not null && options.CompressedDocumentMode != CompressedDocumentReadMode.ExtractedText)
            throw new InvalidDataException("IFilter保存来源不能冒充原始部件读取。");
    }
}
