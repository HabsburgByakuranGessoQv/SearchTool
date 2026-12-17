namespace Search.Contracts;

/// <summary>Deep is a search orchestration mode, never a physical reader mode.</summary>
public static class DeepDocumentSearch
{
    // Keep public starts/imported templates closed until all entry points and
    // unsupported-source outcomes have been integrated. Not a user setting.
    public static bool Available => false;
    public static string Description =>
        "仅支持普通本机文件的已支持压缩文档格式；整表达式先查正文，不满足或待确认才查同源原始部件，不合并规则或计数。" +
        (Available ? "其他类型保持普通读取。" : "当前尚未开放执行，可保留载入条件。");

    public static void ValidateScope(ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CompressedDocumentMode != CompressedDocumentReadMode.Deep) return;
        if (request.ResultScope is not null || request.SearchArchives || request.SearchMailAttachments ||
            request.DeferMatchCounts || request.Target != SearchTarget.Files ||
            request.SelectedRules is null ||
            request.Content is null && !request.SelectedRules.Any(rule => rule is { NameOnly: false }) ||
            request.Content?.Type == ConditionType.FileHash ||
            request.SelectedRules.Any(rule => rule is null || rule.Condition is null || rule.Condition.Type == ConditionType.FileHash))
            throw new ArgumentException("Deep目前限定普通本机文件的完整正文条件，不支持结果范围、容器成员、文件夹、摘要条件或按需统计。");
    }

    public static void RequireAvailable(ScanRequest request)
    {
        ValidateScope(request);
        if (request.CompressedDocumentMode == CompressedDocumentReadMode.Deep && !Available)
            throw new NotSupportedException("Deep端到端接线尚未完成，目前不允许启动或载入为可执行条件；未改用其他读取方式。");
    }

    public static CompressedDocumentReadMode FirstReadMode(CompressedDocumentReadMode mode) => mode switch
    {
        CompressedDocumentReadMode.ExtractedText or CompressedDocumentReadMode.RawTextParts => mode,
        CompressedDocumentReadMode.Deep => CompressedDocumentReadMode.ExtractedText,
        _ => throw new ArgumentException("压缩文档读取方式无效。")
    };
}
