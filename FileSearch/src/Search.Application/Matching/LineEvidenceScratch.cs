using System.Collections.Concurrent;

namespace Search.Application;

internal sealed class LineEvidenceScratch : FileStream
{
    private const string Suffix = ".line-evidence";
    private static readonly ConcurrentDictionary<string, byte> active = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly string path;

    private LineEvidenceScratch(string path) : base(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
        65536, FileOptions.SequentialScan | FileOptions.DeleteOnClose) => this.path = path;

    internal static Stream Open()
    {
        var root = CandidateSpool.LocalDirectory(Path.GetTempPath());
        var path = Path.Combine(root, Guid.NewGuid().ToString("N") + Suffix);
        if (!active.TryAdd(path, 0)) throw new IOException("无法创建长行匹配临时文件。");
        try { return new LineEvidenceScratch(path); }
        catch { active.TryRemove(path, out _); throw; }
    }

    internal static bool IsOwned(string path) => path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) && active.ContainsKey(path);

    protected override void Dispose(bool disposing)
    {
        try { base.Dispose(disposing); }
        finally { if (disposing) active.TryRemove(path, out _); }
    }
}
