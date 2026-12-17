namespace Search.Application;

/// <summary>Metadata observed on the pinned source handle, never by reopening its alias.</summary>
public sealed record LinkedContentMetadata(long Size, DateTimeOffset ModifiedUtc, DateTimeOffset CreatedUtc,
    DateTimeOffset AccessedUtc, FileAttributes Attributes)
{
    public void Validate()
    {
        if (Size is < 0 or > 1024L * 1024 * 1024 || (Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            new[] { ModifiedUtc, CreatedUtc, AccessedUtc }.Any(value => value.Offset != TimeSpan.Zero || value < DateTimeOffset.FromFileTime(0)))
            throw new InvalidDataException("链接固定文件元数据无效。");
    }
}
