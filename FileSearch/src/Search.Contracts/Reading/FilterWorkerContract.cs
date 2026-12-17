using System.Text.Json.Serialization;

namespace Search.Contracts;

// Private worker file protocol, not a public scan setting or an approval capability.
public sealed record FilterWorkerRequest(
    [property: JsonRequired] int Format, [property: JsonRequired] string RequestId,
    [property: JsonRequired] string Extension, [property: JsonRequired] string ModulePath,
    [property: JsonRequired] string ModuleSha256, [property: JsonRequired] Guid FilterClass,
    [property: JsonRequired] string Architecture, [property: JsonRequired] string SourceSha256,
    [property: JsonRequired] long SourceBytes);
public sealed record FilterTextChunk([property: JsonRequired] uint Id, [property: JsonRequired] uint BreakType,
    [property: JsonRequired] uint Locale, [property: JsonRequired] uint SourceId,
    [property: JsonRequired] uint SourceStart, [property: JsonRequired] uint SourceLength, [property: JsonRequired] string Text);
public sealed record FilterWorkerResponse([property: JsonRequired] int Format, [property: JsonRequired] string RequestId,
    [property: JsonRequired] string ModuleSha256, [property: JsonRequired] Guid FilterClass,
    [property: JsonRequired] string SourceSha256, [property: JsonRequired] long SourceBytes,
    [property: JsonRequired] string Architecture, [property: JsonRequired] FilterTextChunk[] Chunks,
    [property: JsonRequired] bool SkippedValues);

public static class FilterWorkerContract
{
    public const int Format = 2;
    public const long MaximumSourceBytes = 256L * 1024 * 1024;
    public const int MaximumRequestBytes = 65536;
    public const long MaximumOutputBytes = 64L * 1024 * 1024;
    public static void Validate(FilterWorkerRequest value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Format != Format || !Guid.TryParseExact(value.RequestId, "N", out var id) || id == Guid.Empty ||
            value.Extension is null || value.Extension.Length is < 2 or > 17 || value.Extension[0] != '.' ||
            !value.Extension.Skip(1).All(char.IsAsciiLetterOrDigit) || value.FilterClass == Guid.Empty ||
            value.Architecture is not ("X86" or "X64") || value.SourceBytes is < 0 or > MaximumSourceBytes ||
            string.IsNullOrWhiteSpace(value.ModulePath) || value.ModulePath.Length > 30000 || value.ModulePath.Any(char.IsControl) ||
            !PreviewLayoutContract.WellFormed(value.ModulePath) || !Hash(value.ModuleSha256) || !Hash(value.SourceSha256))
            throw new ArgumentException("IFilter私有读取请求无效。");
    }
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);

    public static void ValidateResponse(FilterWorkerRequest request, FilterWorkerResponse response)
    {
        Validate(request); ArgumentNullException.ThrowIfNull(response);
        if (response.Format != Format || response.RequestId != request.RequestId || response.ModuleSha256 != request.ModuleSha256 ||
            response.FilterClass != request.FilterClass || response.SourceSha256 != request.SourceSha256 ||
            response.SourceBytes != request.SourceBytes || response.Architecture != request.Architecture ||
            response.Chunks is null || response.Chunks.Length > 4096)
            throw new ArgumentException("IFilter回执与固定读取身份不一致。");
        var ids = new HashSet<uint>(); long total = 0;
        foreach (var chunk in response.Chunks)
        {
            if (chunk is null || chunk.Id == 0 || !ids.Add(chunk.Id) || chunk.BreakType > 4 || chunk.Text is null ||
                chunk.Text.Length > 1024 * 1024 || !PreviewLayoutContract.WellFormed(chunk.Text) || chunk.Text.Contains('\0') ||
                (total += chunk.Text.Length) > 8 * 1024 * 1024)
                throw new ArgumentException("IFilter回执分块或文字预算无效。");
        }
    }
}
