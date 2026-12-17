using System.Runtime.Versioning;
using System.Security.AccessControl;
using Search.Infrastructure.Files;
using Search.Infrastructure.WindowsSandbox;

namespace Search.Infrastructure.Reading;

[SupportedOSPlatform("windows")]
internal sealed class ReaderWorkerAssets
{
    private readonly string? runtimeDirectory;

    private ReaderWorkerAssets(string directory, string? runtimeDirectory)
    {
        Directory = directory;
        this.runtimeDirectory = runtimeDirectory;
    }

    internal string Directory { get; }

    internal static ReaderWorkerAssets Standalone(string directory) =>
        new(LocalSourcePathPolicy.Validate(directory), null);

    internal static ReaderWorkerAssets NativeTextFromVerifiedStage(string root)
    {
        var worker = LocalSourcePathPolicy.Validate(Path.Combine(root, "text-worker"));
        // Full-lease recovery may contain the old managed runtime. Never
        // grant that runtime to a native-only worker, even in that case.
        var entries = System.IO.Directory.EnumerateFileSystemEntries(worker)
            .Select(path => "text-worker/" + Path.GetFileName(path));
        var marker = LocalSourcePathPolicy.Validate(Path.Combine(root, ReaderAssetLayout.NativeTextMarker));
        if (!ReaderAssetLayout.ValidNativeTextEntries(entries) ||
            !ReaderAssetLayout.HasNativeTextMarker(root) ||
            new FileInfo(marker).Length != ReaderAssetLayout.NativeTextMarkerContent.Length ||
            File.ReadAllText(marker, System.Text.Encoding.UTF8) != ReaderAssetLayout.NativeTextMarkerContent)
            throw new InvalidDataException("Native text worker layout differs.");
        return new(worker, null);
    }

    // Only the configured, manifest-verified asset lease can supply the shared runtime.
    // Older verified trees contain self-contained workers and have no runtime directory.
    internal static ReaderWorkerAssets FromVerifiedStage(string root, string workerDirectory)
    {
        var worker = LocalSourcePathPolicy.Validate(Path.Combine(root, workerDirectory));
        var runtime = LocalSourcePathPolicy.Validate(Path.Combine(root, "runtime"));
        FileAttributes attributes;
        try { attributes = File.GetAttributes(runtime); }
        catch (FileNotFoundException) { return new(worker, null); }
        catch (DirectoryNotFoundException) { return new(worker, null); }
        if ((attributes & FileAttributes.Directory) == 0)
            throw new IOException("读取组件运行时目录不可用。");
        return new(worker, runtime);
    }

    internal void GrantTo(SandboxProcess sandbox)
    {
        sandbox.Grant(Directory, FileSystemRights.ReadAndExecute, directory: true);
        if (runtimeDirectory is not null)
            sandbox.Grant(runtimeDirectory, FileSystemRights.ReadAndExecute, directory: true);
    }
}
