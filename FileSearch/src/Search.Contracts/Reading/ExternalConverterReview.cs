using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

// Binds the full reviewed decision. A digest cannot prove that a human approved
// it; only the separate explicit approval flow may pass this to Host composition.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExternalConverterReview([property: JsonRequired] string? ExpectedStamp, [property: JsonRequired] long ExpectedRevision,
    [property: JsonRequired] bool Enable, [property: JsonRequired] ExternalConverterPlan[] Plans, [property: JsonRequired] string ReviewedSha256);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExternalConverterState([property: JsonRequired] bool Available, [property: JsonRequired] bool RuntimeEnabled,
    [property: JsonRequired] long RuntimeRevision, [property: JsonRequired] string? SavedStamp, [property: JsonRequired] bool SavedEnabled,
    [property: JsonRequired] ExternalConverterPlan[] Plans, [property: JsonRequired] string Notice);

public static class ExternalConverterReviewContract
{
    public static ExternalConverterReview Freeze(ExternalConverterReview value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.ExpectedRevision < 0 || value.ExpectedStamp is { } stamp &&
            (stamp.Length != 64 || stamp.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F'))))
            throw new ArgumentException("转换器复核版本或配置身份无效。");
        var plans = CopyPlans(value.Plans);
        if (value.ReviewedSha256 != Digest(value.Enable, plans))
            throw new ArgumentException("转换器复核内容与完整计划不一致。");
        return value with { Plans = plans };
    }
    public static ExternalConverterPlan[] CopyPlans(ExternalConverterPlan[] plans)
    {
        ArgumentNullException.ThrowIfNull(plans);
        if (plans.Length > 64) throw new ArgumentException("转换器配置最多64种类型。");
        var copy = plans.Select(ExternalConverterContract.Copy).ToArray();
        if (copy.Select(plan => plan.Extension).Distinct(StringComparer.OrdinalIgnoreCase).Count() != copy.Length)
            throw new ArgumentException("转换器配置不能重复同一类型。");
        if (JsonSerializer.SerializeToUtf8Bytes(copy, Protocol.Json).Length > 240 * 1024)
            throw new ArgumentException("转换器配置总量超过预算。");
        return copy;
    }
    public static string Digest(bool enable, ExternalConverterPlan[] plans) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { Format = 1, Enable = enable, Plans = CopyPlans(plans) }, Protocol.Json)));
}
