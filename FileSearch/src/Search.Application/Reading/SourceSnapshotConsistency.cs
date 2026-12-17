namespace Search.Application;

internal static class SourceSnapshotConsistency
{
    internal static void ObserveIdentity(Dictionary<WordListFileIdentity, string> hashes, WordListFileIdentity? identity, string sha256)
    {
        if (identity is null) return;
        if (hashes.TryGetValue(identity, out var previous) && !string.Equals(previous, sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("同一来源在准备扫描时发生变化，请重新检查后重试。");
        hashes[identity] = sha256;
    }

    internal static void Observe(Dictionary<string, string> hashes, string path, string sha256)
    {
        var key = char.ToUpperInvariant(path[0]) + path[1..];
        if (hashes.TryGetValue(key, out var previous) && !string.Equals(previous, sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("同一来源在准备扫描时发生变化，请重新检查后重试。");
        hashes[key] = sha256;
    }
}
