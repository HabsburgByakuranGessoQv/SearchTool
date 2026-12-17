using System.Text;
using Search.Infrastructure.WindowsSandbox;

namespace Search.Infrastructure.Reading;

internal static class JavaRuntimePath
{
    internal const string Unsupported = "UnsupportedJavaRuntimePath";
    internal const string UnsupportedReason = "文档读取组件的运行路径过长，请使用较短的本机路径后重查。";

    // The bundled Windows launcher builds the JVM DLL path in a 260-byte UTF-8 buffer.
    internal static bool Fits(string binDirectory) =>
        Encoding.UTF8.GetByteCount(Path.Combine(binDirectory, "server", "jvm.dll")) < 260;

    // Prefer the existing compact slot before the ordinary publication reaches
    // the Windows runtime's path-sensitive startup region. The frozen JRE
    // contains neighboring native libraries with names longer than jvm.dll.
    // The ordinary layout failed in real reads even with a 257-byte JVM path.
    // This is a layout preference, not a new rejection limit for compact slots.
    internal const string NativeLibraryPathBudget = "api-ms-win-core-processenvironment-l1-1-0.dll";
    internal static bool PreferOrdinaryWorkspace(string binDirectory) => Fits(binDirectory) &&
        Encoding.UTF8.GetByteCount(Path.Combine(binDirectory, NativeLibraryPathBudget)) < 260;

    internal static bool CanLaunch(string executable)
    {
        var name = Path.GetFileName(executable);
        if (!name.Equals("javaw.exe", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("java.exe", StringComparison.OrdinalIgnoreCase))
            return true;
        return Fits(Path.GetDirectoryName(executable)!);
    }

    internal static string ScratchRoot(string configuredRoot, string assets)
    {
        if (!assets.Any(char.IsSurrogate) || !configuredRoot.Any(char.IsSurrogate))
            return configuredRoot;

        // The JVM enumerates service descriptors through the bootstrap JAR path as well.
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local) || local.Any(char.IsSurrogate))
            throw new IOException("文档读取组件找不到可用的临时目录，请使用不含表情符号的本机临时目录。");
        return Path.Combine(local, "FileSearch", "SandboxWorkspace");
    }

    internal static string[] WorkerArguments(SandboxProcess sandbox, string assets, string worker, params string[] arguments)
    {
        var classes = Path.Combine(assets, "classes");
        if (!assets.Any(char.IsSurrogate))
            return ["-cp", classes + Path.PathSeparator + Path.Combine(assets, ReaderAssetLayout.ParserJarName), worker, .. arguments];

        var bootstrap = sandbox.StageJavaBootstrap(Path.Combine(classes, "reader-bootstrap.jar"));
        return ["-Xbootclasspath/a:" + bootstrap, "-cp", bootstrap, "ReaderBootstrap", assets, worker, .. arguments];
    }
}
