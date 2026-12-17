using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Contracts;

namespace Search.Application;

// Parsing and validation stay separate from file selection and window state.
internal static class SavedScanConditions
{
    internal const int MaximumBytes = SavedScanConditionsContract.MaximumBytes;
    private const string FileKind = "file-search-conditions";
    private static readonly JsonSerializerOptions Json = new(Protocol.Json)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private sealed record FileContent(string Kind, int Format, ScanRequest Request);

    internal static byte[] Encode(ScanRequest request)
    {
        var prepared = Prepare(request);
        var content = new FileContent(FileKind, RequiredFormat(prepared), prepared);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(content, Json);
        // The desktop writer may add a UTF-8 marker to the file.
        if (bytes.Length > MaximumBytes - 3) throw new ArgumentException("查找条件过多，无法保存到一个文件。");
        return bytes;
    }

    internal static ScanRequest Decode(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaximumBytes) throw new ArgumentException("查找条件文件为空或过大。");
        if (LegacyCriteriaContainer.IsContainer(bytes))
        {
            _ = LegacyCriteriaInspection.Read(LegacyCriteriaDocument.Read(bytes));
            throw new ArgumentException("这个条件文件来自原软件，目前无法准确载入。当前查找条件没有改变，请在原软件查看后重新设置。");
        }
        if (bytes.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) bytes = bytes[3..];
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = Json.MaxDepth });
            RejectDuplicates(document.RootElement);
            var content = document.RootElement.Deserialize<FileContent>(Json);
            if (content is null || content.Kind != FileKind || content.Format is < 1 or > SavedScanConditionsContract.Format || content.Request is null)
                throw new ArgumentException("无法识别这个查找条件文件。");
            if (content.Format < SavedScanConditionsContract.LargeRootFormat &&
                content.Request.Roots is { Length: > ScanPathTextContract.LegacyMaximumRoots })
                throw new ArgumentException("旧格式不能携带超过原版本限制的查找位置。");
            if (content.Format < SavedScanConditionsContract.LargeFuzzyFormat && LegacyFuzzyBudget.Exceeded147(content.Request))
                throw new ArgumentException("查找条件文件包含原版本不支持的近似条件数量。");
            if (content.Format != RequiredFormat(content.Request))
                throw new ArgumentException("查找条件版本与读取选择或FILELIST来源不一致。");
            var prepared = Prepare(content.Request);
            // A compact input can grow when encoded for the response or a later save.
            _ = Encode(prepared);
            return prepared;
        }
        catch (JsonException error) { throw new ArgumentException("查找条件文件损坏或包含不支持的内容。", error); }
    }

    internal static int RequiredFormat(ScanRequest request) =>
        LinkedScanSelectionContract.HasDriveRoot(request.LinkedScan) ? SavedScanConditionsContract.LinkedDriveRootFormat :
        request.Roots is { Length: > ScanPathTextContract.LegacyMaximumRoots } ? SavedScanConditionsContract.LargeRootFormat :
        LegacyFuzzyBudget.Exceeded147(request) ? SavedScanConditionsContract.LargeFuzzyFormat :
        request.ExpandCompoundTar ? SavedScanConditionsContract.CompoundTarRequestFormat :
        LegacyFuzzyBudget.Exceeded(request) ? SavedScanConditionsContract.ExpandedFuzzyFormat :
        request.LinkedScan is not null ? SavedScanConditionsContract.LinkedScanFormat :
        ReferenceFileListSourceContract.Has(request) ? SavedScanConditionsContract.FileListSourceFormat :
        request.ConverterReaders is not null ? SavedScanConditionsContract.ConverterReaderFormat :
        request.FilterReaders is not null ? SavedScanConditionsContract.FilterReaderFormat :
        request.CompressedDocumentMode == CompressedDocumentReadMode.Deep ? SavedScanConditionsContract.DeepFormat : 1;

    private static ScanRequest Prepare(ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ResultScope is not null || request.IsRuleTrial)
            throw new ArgumentException("结果范围和规则试用不能保存为查找条件，请先选择具体位置。");
        // A reusable desktop definition may supply its roots dynamically. Running requests,
        // portable history and word-list preparation retain their non-empty-root requirement.
        return RequestSnapshot.PrepareTemplate(request, allowEmptyRoots: true);
    }

    private static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new ArgumentException("查找条件文件包含重复内容。");
                RejectDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) RejectDuplicates(item);
    }
}
