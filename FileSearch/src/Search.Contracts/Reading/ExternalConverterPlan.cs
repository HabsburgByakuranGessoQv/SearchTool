using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;

namespace Search.Contracts;

public enum ConverterArgumentKind { Literal, InputFile, OutputFile, InstallFolder }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConverterArgument([property: JsonRequired] ConverterArgumentKind Kind,
    [property: JsonRequired] string? Value);

// A portable description only, never an approval or an executable command line.
// Executable and dependencies must later be pinned in a verified private asset tree.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExternalConverterPlan(
    [property: JsonRequired] int Format, [property: JsonRequired] string Extension,
    [property: JsonRequired] string Executable, [property: JsonRequired] string AssetManifestSha256,
    [property: JsonRequired] ConverterArgument[] Arguments);

public static class ExternalConverterContract
{
    public static bool Available => false;
    public const long MaximumSourceBytes = 256L * 1024 * 1024;
    public const int MaximumOutputBytes = 16 * 1024 * 1024;
    public const int MaximumPlanBytes = 64 * 1024;
    public static readonly TimeSpan MaximumDuration = TimeSpan.FromMinutes(2);

    public static ExternalConverterPlan Copy(ExternalConverterPlan value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Format != 1 || value.Extension is not { Length: >= 2 and <= 17 } || value.Extension[0] != '.' ||
            value.Extension.Skip(1).Any(c => !char.IsAsciiLetterOrDigit(c)) || value.Extension != value.Extension.ToLowerInvariant() ||
            !RelativeExecutable(value.Executable) || !Hash(value.AssetManifestSha256) || value.Arguments is not { Length: >= 2 and <= 32 })
            throw new ArgumentException("外部转换器定义的版本、类型、资产或参数数量无效。");
        var arguments = value.Arguments.ToArray();
        var input = 0; var output = 0;
        foreach (var argument in arguments)
        {
            if (argument is null || !Enum.IsDefined(argument.Kind)) throw new ArgumentException("外部转换器参数种类无效。");
            if (argument.Kind == ConverterArgumentKind.Literal)
            {
                if (argument.Value is null || argument.Value.Length > 4096 || !SafeText(argument.Value) ||
                    argument.Value.Contains("$(", StringComparison.Ordinal))
                    throw new ArgumentException("固定参数必须为有界文字，不能包含未解析宏。");
            }
            else if (argument.Value is not null) throw new ArgumentException("来源、输出及资产参数不能携带自行指定的路径。");
            if (argument.Kind == ConverterArgumentKind.InputFile) input++;
            if (argument.Kind == ConverterArgumentKind.OutputFile) output++;
        }
        if (input != 1 || output != 1) throw new ArgumentException("转换器必须各使用一个独立来源和输出参数。");
        var frozen = value with { Arguments = arguments };
        if (JsonSerializer.SerializeToUtf8Bytes(frozen, Protocol.Json).Length > MaximumPlanBytes)
            throw new ArgumentException("外部转换器定义超过预算。");
        return frozen;
    }

    public static string Digest(ExternalConverterPlan value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Copy(value), Protocol.Json)));

    // Called only with Host-owned staging paths after independent approval and
    // containment validation. Return an argv vector, never shell syntax.
    public static string[] BindArguments(ExternalConverterPlan value, string stagedInput, string stagedOutput, string assetRoot)
    {
        var plan = Copy(value);
        foreach (var path in new[] { stagedInput, stagedOutput, assetRoot })
            if (string.IsNullOrWhiteSpace(path) || path.Length > 30000 || !SafeText(path))
                throw new ArgumentException("转换器暂存路径无效。");
        if (string.Equals(stagedInput, stagedOutput, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("转换器输出不得覆盖来源。");
        var result = plan.Arguments.Select(argument => argument.Kind switch
        {
            ConverterArgumentKind.Literal => argument.Value!,
            ConverterArgumentKind.InputFile => stagedInput,
            ConverterArgumentKind.OutputFile => stagedOutput,
            ConverterArgumentKind.InstallFolder => assetRoot,
            _ => throw new ArgumentException("转换器参数种类无效。")
        }).ToArray();
        // Reserve worst-case quoting expansion for the later direct Windows launch.
        if (result.Sum(item => 2L * item.Length + 3) > 30000)
            throw new ArgumentException("转换器展开参数超过进程参数预算。");
        return result;
    }

    private static bool SafeText(string value) => !value.Any(char.IsControl) && PreviewLayoutContract.WellFormed(value);
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static bool RelativeExecutable(string? value) => value is { Length: >= 5 and <= 240 } &&
        value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !value.Contains('\\') &&
        value.Split('/').All(part => part.Length > 0 && part is not "." and not ".." &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') && !part.EndsWith('.'));
}
