using Search.Contracts;

namespace Search.Infrastructure.Discovery;

/// <summary>Immutable discovery hint. Neither identity nor saved paths confer current permission.</summary>
internal sealed record ReparseLinkedCandidate(string Scope, string Link, string Relative, long Size,
    ReparseFileIdentity FileIdentity, ReparseFileIdentity LinkIdentity, ReparseFileIdentity TargetIdentity)
{
    internal static ReparseLinkedCandidate Create(ReparseCompletedDirectory directory, string link,
        string parentRelative, int entryIndex)
    {
        ArgumentNullException.ThrowIfNull(directory);
        if ((uint)entryIndex >= (uint)directory.Entries.Length) throw new ArgumentOutOfRangeException(nameof(entryIndex));
        var entry = directory.Entries[entryIndex];
        if (entry.Attributes.HasFlag(FileAttributes.Directory) || entry.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            directory.LinkIdentity is not { } linkIdentity || directory.TargetIdentity is not { } targetIdentity)
            throw new ArgumentException("不是已确认链接目录中的普通文件候选。");
        var parentAlias = parentRelative.Length == 0 ? link : ReparseTargetScope.AuthorizedDirectory.DescendantPath(link, parentRelative);
        if (parentAlias != directory.Directory) throw new ArgumentException("候选别名与目录来源不一致。");
        var relative = parentRelative.Length == 0 ? entry.Name : parentRelative + "\\" + entry.Name;
        _ = ReparseTargetScope.AuthorizedDirectory.DescendantPath(link, relative);
        return new(directory.Scope, link, relative, entry.Size,
            new(directory.Identity.Volume, entry.FileIdLow, entry.FileIdHigh), linkIdentity, targetIdentity);
    }

    internal void ValidateRead(LinkedFileSource source)
    {
        LinkedFileSourceContract.Validate(source);
        if (source.ScopePath != Scope || source.LinkPath != Link || source.RelativePath != Relative || source.SourceBytes != Size ||
            !Same(source.FileIdentity, FileIdentity) || !Same(source.LinkIdentity, LinkIdentity) || !Same(source.DirectoryIdentity, TargetIdentity))
            throw new IOException("候选与完整读取的链接、目标或文件身份不一致，未发布扫描结果。");
    }

    private static bool Same(LinkedFileIdentity left, ReparseFileIdentity right) =>
        left.Volume == right.Volume && left.Low == right.Low && left.High == right.High;
}
