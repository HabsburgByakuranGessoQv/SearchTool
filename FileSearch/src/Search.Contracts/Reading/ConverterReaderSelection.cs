using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConverterReaderSelection([property: JsonRequired] int Format,
    [property: JsonRequired] ExternalConverterPlan[] Plans);

public static class ConverterReaderSelectionContract
{
    public static bool Same(ConverterReaderSelection? left, ConverterReaderSelection? right)
    {
        var first = Copy(left); var second = Copy(right);
        if (first is null || second is null) return first is null && second is null;
        return first.Plans.Select(ExternalConverterContract.Digest).SequenceEqual(second.Plans.Select(ExternalConverterContract.Digest));
    }
    public static ConverterReaderSelection? Copy(ConverterReaderSelection? value)
    {
        if (value is null) return null;
        if (value.Format != 1 || value.Plans is not { Length: > 0 }) throw new ArgumentException("转换器搜索选择版本或数量无效。");
        return new(1, ExternalConverterReviewContract.CopyPlans(value.Plans));
    }
    public static void ValidateScope(ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Copy(request.ConverterReaders) is not { } selected) return;
        if (request.FilterReaders is not null || request.CompressedDocumentMode != CompressedDocumentReadMode.ExtractedText ||
            request.ResultScope is not null || request.SearchArchives || request.SearchMailAttachments || request.DeferMatchCounts ||
            request.ProcessingStrategy == SearchProcessingStrategy.Deferred || request.Target != SearchTarget.Files ||
            request.SelectedRules is null || request.Content is null && !request.SelectedRules.Any(rule => rule is { NameOnly: false }) ||
            request.Content?.Type == ConditionType.FileHash || request.SelectedRules.Any(rule => rule is null || rule.Condition is null || rule.Condition.Type == ConditionType.FileHash) ||
            selected.Plans.Any(plan => DocumentReaderSelection.IsDisabled(request.DocumentReaders, plan.Extension)))
            throw new ArgumentException("外部转换器仅支持普通文件完整正文扫描，不能与其他来源、容器、摘要、结果范围或按需检查混用。");
    }
    public static void RequireAvailable(ScanRequest request)
    {
        ValidateScope(request);
        if (request.ConverterReaders is not null && !ExternalConverterContract.Available)
            throw new NotSupportedException("外部转换器搜索尚未开放。");
    }
    public static bool Matches(ExternalConverterPlan plan, ConverterContentIdentity identity) =>
        plan.Extension == identity.Extension && plan.AssetManifestSha256 == identity.AssetManifestSha256 &&
        ExternalConverterContract.Digest(plan) == identity.PlanSha256;
}
