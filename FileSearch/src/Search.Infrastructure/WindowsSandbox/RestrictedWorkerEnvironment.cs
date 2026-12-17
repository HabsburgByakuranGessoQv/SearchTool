namespace Search.Infrastructure.WindowsSandbox;

// Opt-in environment for native plugin workers. No inherited DOTNET/COM/profiler,
// proxy, credential or user search-path variables enter the child.
internal static class RestrictedWorkerEnvironment
{
    internal static Dictionary<string, string> Create(string executable, string scratch, string system)
    {
        var windows = Path.GetDirectoryName(system) ?? throw new ArgumentException("系统目录无效。");
        var assets = Path.GetDirectoryName(executable) ?? throw new ArgumentException("组件目录无效。");
        if (new[] { windows, system, assets, scratch }.Any(path => !Path.IsPathFullyQualified(path) ||
            path.Contains(';') || path.Any(char.IsControl))) throw new ArgumentException("受限进程目录无效。");
        return new(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = windows, ["WINDIR"] = windows,
            ["PATH"] = assets + ";" + system,
            ["TEMP"] = scratch, ["TMP"] = scratch, ["HOME"] = scratch, ["USERPROFILE"] = scratch,
            ["DOTNET_MULTILEVEL_LOOKUP"] = "0", ["DOTNET_EnableDiagnostics"] = "0",
            ["COMPlus_EnableDiagnostics"] = "0"
        };
    }
}
