using System.Text.Json.Serialization;

namespace Search.Contracts;

// Evidence only, not a plan, path, permission or proof of complete extraction.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConverterContentIdentity(
    [property: JsonRequired] int Format, [property: JsonRequired] string Extension,
    [property: JsonRequired] string PlanSha256, [property: JsonRequired] string AssetManifestSha256,
    [property: JsonRequired] string SourceSha256, [property: JsonRequired] long SourceBytes,
    [property: JsonRequired] string OutputSha256);

public static class ConverterContentIdentityContract
{
    public static void Validate(ConverterContentIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.Format != 1 || identity.Extension is not { Length: >= 2 and <= 17 } extension || extension[0] != '.' ||
            extension.Skip(1).Any(c => !char.IsAsciiLetterOrDigit(c)) || extension != extension.ToLowerInvariant() ||
            identity.SourceBytes is < 0 or > ExternalConverterContract.MaximumSourceBytes ||
            !Hash(identity.PlanSha256) || !Hash(identity.AssetManifestSha256) || !Hash(identity.SourceSha256) || !Hash(identity.OutputSha256))
            throw new ArgumentException("外部转换器来源身份无效。");
    }
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);
}
