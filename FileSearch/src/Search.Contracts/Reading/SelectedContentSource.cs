using System.Text.Json.Serialization;

namespace Search.Contracts;

// Absent on old records. Identifies the selected route, not a complete-document proof.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SelectedContentSource(
    [property: JsonRequired] int Format,
    [property: JsonRequired] string Route,
    [property: JsonRequired] string SourceHash,
    [property: JsonRequired] string LayoutIdentity)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FilterContentIdentity? Filter { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ConverterContentIdentity? Converter { get; init; }
}

public static class SelectedContentSourceContract
{
    public const string RawDocumentParts = "rawDocumentParts-v1";
    public const string FilterBody = "ifilter-body-v2";
    public const string ConverterBody = "external-converter-utf8-v1";
    public static void ValidateIdentity(SelectedContentSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var raw = source.Route == RawDocumentParts && source.Format == 1 && source.Filter is null && source.Converter is null;
        var filter = source.Route == FilterBody && source.Format == 2 && source.Filter is not null && source.Converter is null;
        var converter = source.Route == ConverterBody && source.Format == 3 && source.Converter is not null && source.Filter is null;
        if ((!raw && !filter && !converter) || !Hash(source.SourceHash) || source.LayoutIdentity is not { Length: 67 } layout ||
            !(layout.StartsWith("v1:", StringComparison.Ordinal) || (filter || converter) && layout.StartsWith("v2:", StringComparison.Ordinal)) || !Hash(layout[3..]))
            throw new ArgumentException("保存的文字来源路线或布局身份无效。");
        if (filter)
        {
            FilterContentIdentityContract.Validate(source.Filter!);
            if (!StringComparer.OrdinalIgnoreCase.Equals(source.SourceHash, source.Filter!.SourceSha256))
                throw new ArgumentException("IFilter来源摘要与所选文字来源不一致。");
        }
        if (converter)
        {
            ConverterContentIdentityContract.Validate(source.Converter!);
            if (!StringComparer.OrdinalIgnoreCase.Equals(source.SourceHash, source.Converter!.SourceSha256))
                throw new ArgumentException("转换器来源摘要与所选文字来源不一致。");
        }
    }
    public static void Validate(ResultItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        LinkedFileSourceContract.ValidateResult(item);
        UnselectedContentSource.Validate(item);
        if (item.JointContentRejection is not null && !UnselectedContentSource.IsJoint(item.Provider))
            throw new ArgumentException("联合拒绝证明不能混入单来源结果。");
        if (item.SelectedContentSource is not { } source) return;
        ValidateIdentity(source);
        if (!StringComparer.OrdinalIgnoreCase.Equals(source.SourceHash, item.SourceHash) ||
            !StringComparer.OrdinalIgnoreCase.Equals(source.LayoutIdentity, item.ScanLayoutIdentity) ||
            item.IsDirectory || item.ArchiveMember is not null || item.MailAttachment is not null || item.DeferredSearch is not null ||
            item.FileHashes is not null || item.Provider != "document:segments-v1" || item.Coverage != ReadCoverage.Partial || item.CountComplete)
            throw new ArgumentException("保存的文字来源路线与结果身份不一致。");
        if (source.Route == RawDocumentParts && (item.Match != MatchStatus.Matched || !SupportsRawParts(item.Extension)))
            throw new ArgumentException("保存的原始部件来源与结果不一致。");
        if (source.Filter is { } filter && (filter.SourceBytes != item.Size ||
            !string.Equals(filter.Extension, item.Extension, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("IFilter来源大小或文件类型与结果不一致。");
        if (source.Converter is { } converted && (converted.SourceBytes != item.Size ||
            !string.Equals(converted.Extension, item.Extension, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("转换器来源大小或类型与结果不一致。");
    }
    public static bool SupportsRawParts(string extension) => extension.ToLowerInvariant() is
        ".docx" or ".docm" or ".dotx" or ".dotm" or ".xlsx" or ".xlsm" or ".xltx" or ".xltm" or ".xlsb" or ".pptx" or ".pptm" or ".potx" or ".potm" or ".ppsx" or ".ppsm" or
        ".odt" or ".ott" or ".ods" or ".odp" or ".epub" or ".xps" or ".vsdx";
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
