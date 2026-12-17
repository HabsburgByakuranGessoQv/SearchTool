using System.Collections.ObjectModel;
using Search.Contracts;

namespace Search.Infrastructure.Reading.Ocr;

// Inert, path-bound execution description. It is NOT a launch capability: the
// future adapter must admit a product-trusted release, pin assets and input, grant
// only read/execute to the separate asset tree, apply this exact environment, and
// supervise an AppContainer with no network capabilities or child processes.
internal sealed class TesseractExecutionPlan
{
    internal static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(60);
    internal const long MaximumOutputBytes = TesseractTsv.MaximumBytes;
    internal const long MaximumProcessBytes = 768L * 1024 * 1024;
    internal const long MaximumJobBytes = 1024L * 1024 * 1024;
    private TesseractExecutionPlan(string executable, string workingDirectory, string output,
        string[] arguments, Dictionary<string, string> environment, string identity)
    {
        Executable = executable; WorkingDirectory = workingDirectory; Output = output;
        Arguments = Array.AsReadOnly(arguments); Environment = new ReadOnlyDictionary<string, string>(environment);
        InvocationIdentity = identity;
    }
    internal string Executable { get; }
    internal string WorkingDirectory { get; }
    internal string Output { get; }
    internal ReadOnlyCollection<string> Arguments { get; }
    internal ReadOnlyDictionary<string, string> Environment { get; }
    internal string InvocationIdentity { get; }

    internal static TesseractExecutionPlan Create(TesseractDeployment deployment, OcrOptions options, string inputSha256,
        OcrPageGeometry page, string assetDirectory, string scratchDirectory, string systemDirectory)
    {
        // Canonical invocation is regenerated, never accepted as arbitrary caller
        // switches. Paths are lexical only here: live handle admission is mandatory
        // in the future adapter and must not be inferred from this method succeeding.
        var invocation = TesseractInvocationPlan.Create(deployment, options, inputSha256, page);
        var assets = DirectoryName(assetDirectory); var scratch = DirectoryName(scratchDirectory);
        var system = DirectoryName(systemDirectory);
        if (!Path.GetFileName(system).Equals("System32", StringComparison.OrdinalIgnoreCase))
            throw Invalid("系统目录必须由运行宿主提供明确的System32位置。");
        var windows = Path.GetDirectoryName(system) ?? throw Invalid("系统根目录无效。");
        if (Overlaps(assets, scratch) || Overlaps(assets, windows) || Overlaps(scratch, windows))
            throw Invalid("OCR只读资产、可写工作目录和系统目录必须互相隔离。");
        var modelDirectory = Path.Combine(assets, "tessdata");
        var arguments = invocation.Arguments.ToArray();
        // Replace only the canonical, fixed model argument. The unbound logical
        // identity remains stable across private GUID workspaces.
        if (arguments.Length != 12 || arguments[2] != "--tessdata-dir" || arguments[3] != "assets/tessdata")
            throw Invalid("OCR固定调用协议已变化，需同步执行适配，不自动降级。");
        arguments[3] = modelDirectory;
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = windows, ["WINDIR"] = windows,
            ["PATH"] = assets + ";" + system,
            ["TEMP"] = scratch, ["TMP"] = scratch, ["HOME"] = scratch, ["USERPROFILE"] = scratch,
            ["TESSDATA_PREFIX"] = modelDirectory,
            ["OMP_THREAD_LIMIT"] = "1", ["OMP_NUM_THREADS"] = "1", ["OMP_DYNAMIC"] = "FALSE",
            ["LANG"] = "C", ["LC_ALL"] = "C"
        };
        return new(Path.Combine(assets, "tesseract.exe"), scratch, Path.Combine(scratch, "recognition.tsv"),
            arguments, environment, invocation.Identity);
    }

    private static string DirectoryName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 30000 || !PreviewLayoutContract.WellFormed(value) || value.Any(char.IsControl) || value.Contains(';') ||
            value.Length < 4 || !char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] != '\\' ||
            value.Contains('/') || value.AsSpan(2).Contains(':')) throw Invalid("OCR执行目录不是明确的本机绝对路径。");
        var parts = value[3..].Split('\\');
        if (parts.Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
            part.IndexOfAny(['"', '<', '>', '|', '?', '*']) >= 0)) throw Invalid("OCR执行目录包含不确定的路径分量。");
        var full = Path.GetFullPath(value);
        if (!string.Equals(full, value, StringComparison.OrdinalIgnoreCase)) throw Invalid("OCR执行目录不能依赖路径规范化。");
        return full;
    }
    private static bool Overlaps(string left, string right) =>
        left.Equals(right, StringComparison.OrdinalIgnoreCase) || left.StartsWith(right + "\\", StringComparison.OrdinalIgnoreCase) ||
        right.StartsWith(left + "\\", StringComparison.OrdinalIgnoreCase);
    private static ArgumentException Invalid(string reason) => new(reason);
}
