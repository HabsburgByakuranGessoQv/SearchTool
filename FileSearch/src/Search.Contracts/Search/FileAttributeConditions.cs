namespace Search.Contracts;

/// <summary>Query predicates only. These flags never authorize changing source-file attributes.</summary>
public static class FileAttributeConditions
{
    public const FileAttributes DosMetadata = FileAttributes.ReadOnly | FileAttributes.Hidden |
        FileAttributes.System | FileAttributes.Archive;
    public const FileAttributes FileSystemMetadata = FileAttributes.Compressed | FileAttributes.Encrypted |
        FileAttributes.SparseFile | FileAttributes.NotContentIndexed;
    public const FileAttributes Supported = DosMetadata | FileSystemMetadata;

    public static bool IsValid(FileAttributes required, FileAttributes excluded) =>
        ((required | excluded) & ~Supported) == 0 && (required & excluded) == 0;

    /// <summary>Null means requested metadata is unknown, not that the attribute is absent.</summary>
    public static bool? Match(FileAttributes required, FileAttributes excluded, FileAttributes actual, FileAttributes known)
    {
        if (!IsValid(required, excluded) || (known & ~Supported) != 0)
            throw new ArgumentException("文件属性条件或已知属性范围无效。");
        // A verified contradiction is enough to exclude even if a different attribute is unknown.
        if ((actual & required & known) != (required & known) || (actual & excluded & known) != 0)
            return false;
        return ((required | excluded) & ~known) == 0 ? true : null;
    }
}
