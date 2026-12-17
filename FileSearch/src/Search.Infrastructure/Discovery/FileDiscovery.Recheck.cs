using Search.Application;
using Search.Contracts;
using Search.Engine;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Discovery;

public sealed partial class FileDiscovery
{
    public Task<DiscoveredResource> RecheckAsync(ScanRequest request, ResultScopeMember member, CancellationToken cancellationToken) =>
        RecheckAsync(request, member, new WindowsPathSemantics(), cancellationToken);

    internal async Task<DiscoveredResource> RecheckAsync(ScanRequest request, ResultScopeMember member,
        WindowsPathSemantics paths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(member);
        if (member.MailAttachment is not null) throw new NotSupportedException("暂不支持重新检查邮件附件。");
        if (member.ArchiveMember is not null) throw new NotSupportedException("暂不支持重新检查压缩包内部文件。");
        ValidateFileConditions(request);
        if (request.NameCondition is not null && !string.IsNullOrEmpty(request.NameContains))
            throw new ArgumentException("请只使用一组名称条件。");
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        string[] excluded;
        try { excluded = request.ExcludedRoots.Select(LocalSourcePathPolicy.ValidateEnumerated).Select(paths.Normalize).ToArray(); }
        catch (Exception error) when (error is ArgumentException || IsPathFailure(error)) { throw new InvalidExclusionPathException(); }
        try
        {
            var path = paths.Normalize(LocalSourcePathPolicy.ValidateEnumerated(member.Path));
            var excludedMember = paths.IsExcluded(path, excluded);
            var attributes = Attributes(path, out var error, out var failure);
            if (error is not null) return new(path, 0, default, error, IsDirectory: member.IsDirectory) { FailureKind = failure };
            if (UnavailableMember(path, attributes, member.IsDirectory) is { } unavailable) return unavailable;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return new(path, 0, default, "已跳过链接位置。", Excluded: true, IsDirectory: member.IsDirectory);
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            if (isDirectory != member.IsDirectory)
                return new(path, 0, default, "项目类型已变化，本次未读取。", IsDirectory: isDirectory);
            var matcher = request.NameCondition is null ? null : NameConditions.Compile(request.NameCondition, request.MatchCase,
                request.NameScope == FileNameScope.FullPath);
            var folderFilter = new FolderPathFilterPredicate(request.FolderFilter);
            var eligible = !excludedMember && (member.IsDirectory ? IncludesDirectories(request) : request.Target != SearchTarget.Folders);
            var resource = eligible ? ResourceValue(path, request, matcher, folderFilter, cancellationToken, member.IsDirectory) : null;
            if (resource is not null) return resource;
            FileSystemInfo info = member.IsDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            info.Refresh();
            if (!info.Exists) throw new IOException("文件已不存在或无法访问。");
            return new(path, member.IsDirectory ? 0 : ((FileInfo)info).Length,
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero), "文件已不符合本次范围条件。", Excluded: true, IsDirectory: member.IsDirectory);
        }
        catch (Exception error) when (error is ArgumentException || IsPathFailure(error))
        {
            return new(member.Path, 0, default, error is ArgumentException ? "原结果位置不可用。" : PathFailureMessage(error),
                IsDirectory: member.IsDirectory) { FailureKind = PathFailureKind(error) };
        }
    }
}
