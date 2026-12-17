using Search.Contracts;

namespace Search.Infrastructure.Archives;

internal readonly record struct ArchiveWorkerRoute(string Worker, string StagedExtension, bool SingleMember);

/// <summary>Discovery opts in known containers; old direct ZIP inspection stays compatible.</summary>
internal static class ArchiveFormatRoute
{
    internal static ArchiveWorkerRoute Current(string path) =>
        new(Worker(path), StagedExtension(path), HasSingleMemberName(path));

    internal static ArchiveWorkerRoute ForMember(string path, ArchiveMemberRoute? route) => route switch
    {
        null => Current(path),
        ArchiveMemberRoute.ExpandedCompoundTar => ExpandedCompoundTar(path),
        _ => throw new ArgumentException("压缩包成员读取路线无效。", nameof(route))
    };

    // Call only after the selected route is part of the frozen member identity.
    internal static ArchiveWorkerRoute ExpandedCompoundTar(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var staged = path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ? ".tgz" :
            path.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase) ? ".tbz2" :
            path.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase) ? ".txz" : null;
        if (staged is null) throw new ArgumentException("此文件不是支持的复合 TAR 压缩包。", nameof(path));
        return new("TarArchiveWorker", staged, false);
    }
    internal static bool IsDiscoverable(string path) => Path.GetExtension(path).ToLowerInvariant() is ".zip" or ".jar" or ".tar" or ".gz" or ".gzip" or ".7z" or ".rar" or ".bz2" or ".xz" or ".tgz" or ".tbz2" or ".txz";
    internal static bool HasSingleMemberName(string path) => Path.GetExtension(path).ToLowerInvariant() is ".gz" or ".gzip" or ".bz2" or ".xz";
    internal static string SingleMemberName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return name.Length == 0 ? "content" : name;
    }
    internal static string Worker(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".tar" or ".tgz" or ".tbz2" or ".txz" => "TarArchiveWorker",
        ".gz" or ".gzip" => "GzipArchiveWorker",
        ".7z" => "SevenZArchiveWorker",
        ".rar" => "RarArchiveWorker",
        ".bz2" or ".xz" => "SingleStreamArchiveWorker",
        _ => "ArchiveWorker"
    };
    internal static string StagedExtension(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".tar" => ".tar", ".gz" or ".gzip" => ".gz", ".7z" => ".7z", ".rar" => ".rar",
        ".tgz" => ".tgz", ".tbz2" => ".tbz2", ".txz" => ".txz",
        ".bz2" => ".bz2", ".xz" => ".xz", _ => ".zip"
    };
}

