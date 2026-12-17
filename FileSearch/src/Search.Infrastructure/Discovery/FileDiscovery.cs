using System.Runtime.CompilerServices;
using System.IO.Enumeration;
using Search.Application;
using Search.Contracts;
using Search.Engine;
using Search.Infrastructure.Files;
using Search.Infrastructure.Archives;

namespace Search.Infrastructure.Discovery;

/// <summary>Streams directories without following links. Overlapping roots are removed before walking.</summary>
public sealed partial class FileDiscovery : IFileDiscovery, IResultMemberDiscovery, IFileRecheckDiscovery, IArchiveFileDiscovery, IMailFileDiscovery
{
    internal readonly record struct DirectoryEntry(string Path, FileAttributes Attributes);
    private readonly Func<string, bool, IEnumerator<DirectoryEntry>> enumerate;
    private readonly Func<string, string> validateScopeMember = LocalSourcePathPolicy.ValidateEnumerated;

    public FileDiscovery() => enumerate = EnumerateEntries;

    internal FileDiscovery(Func<string, string> validateScopeMember) : this() =>
        this.validateScopeMember = validateScopeMember ?? throw new ArgumentNullException(nameof(validateScopeMember));

    internal FileDiscovery(Func<string, bool, IEnumerator<string>> enumerate)
    {
        ArgumentNullException.ThrowIfNull(enumerate);
        this.enumerate = (path, directoriesOnly) => Wrap(enumerate(path, directoriesOnly));
    }

    internal FileDiscovery(Func<string, bool, IEnumerator<DirectoryEntry>> enumerate, bool useEnumeratedAttributes)
    {
        ArgumentNullException.ThrowIfNull(enumerate);
        if (!useEnumeratedAttributes) throw new ArgumentException("必须使用枚举属性。", nameof(useEnumeratedAttributes));
        this.enumerate = enumerate;
    }

    private static IEnumerator<DirectoryEntry> Wrap(IEnumerator<string> source)
    {
        using (source) while (source.MoveNext()) yield return new(source.Current, 0);
    }

    public IAsyncEnumerable<DiscoveredResource> EnumerateAsync(ScanRequest request, CancellationToken cancellationToken) =>
        EnumerateCoreAsync(request, false, false, cancellationToken);

    public IAsyncEnumerable<DiscoveredResource> EnumerateWithArchivesAsync(ScanRequest request, CancellationToken cancellationToken) =>
        EnumerateCoreAsync(request, true, false, cancellationToken);

    public IAsyncEnumerable<DiscoveredResource> EnumerateWithMailAsync(ScanRequest request, CancellationToken cancellationToken) =>
        EnumerateCoreAsync(request, request.SearchArchives, true, cancellationToken);

    private async IAsyncEnumerable<DiscoveredResource> EnumerateCoreAsync(
        ScanRequest request, bool includeArchives, bool includeMail, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.ResultScope is not null) throw new ArgumentException("结果范围需要逐项检查，不能作为目录扫描。");
        ValidateFileConditions(request);
        if (request.NameCondition is not null && !string.IsNullOrEmpty(request.NameContains))
            throw new ArgumentException("请只使用一组名称条件。", nameof(request));
        var nameMatcher = request.NameCondition is null ? null : NameConditions.Compile(
            request.NameCondition, request.MatchCase, request.NameScope == FileNameScope.FullPath);
        // Validate every input before normalization can open handles or Directory.Exists can resolve it.
        var folderFilter = new FolderPathFilterPredicate(request.FolderFilter);
        var recentFolder = request.FolderFilter is null ? null : new LastFolderFilter(folderFilter.Matches);
        var extensions = request.Extensions.Length == 0 ? null :
            request.Extensions.Select(NormalizeExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var localRoots = new List<string>();
        var localExcluded = new List<string>();
        var validationErrors = new List<DiscoveredResource>();
        ValidateInputs(request.Roots, localRoots);
        var rootErrorCount = validationErrors.Count;
        ValidateInputs(request.ExcludedRoots, localExcluded);
        if (validationErrors.Count != rootErrorCount) throw new InvalidExclusionPathException();
        foreach (var error in validationErrors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return error;
        }
        var paths = new WindowsPathSemantics();
        var uniqueRoots = new List<string>();
        foreach (var input in localRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = paths.Normalize(input);
            var duplicate = false;
            foreach (var prior in uniqueRoots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (paths.Same(prior, root)) { duplicate = true; break; }
            }
            if (!duplicate) uniqueRoots.Add(root);
        }
        var roots = uniqueRoots.ToArray();
        var excluded = localExcluded.Select(paths.Normalize).ToArray();
        var directoryList = new List<string>();
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(root)) directoryList.Add(root);
        }
        var directories = directoryList.ToArray();
        var directoryRoots = directories.ToHashSet(StringComparer.Ordinal);
        var includeDirectories = IncludesDirectories(request);
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        var independentRoots = new List<string>();
        var coveredRoots = new List<string>();
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var covered = false;
            foreach (var parent in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.Equals(root, parent, StringComparison.Ordinal)) continue;
                if (request.IncludeSubfolders ? paths.Within(root, parent) :
                    !directoryRoots.Contains(root) && paths.Same(Path.GetDirectoryName(root), parent))
                { covered = true; break; }
            }
            (covered ? coveredRoots : independentRoots).Add(root);
        }
        // Only retry an explicitly selected covered root if the parent never reached it.
        var coveredBySpelling = coveredRoots.GroupBy(root => root, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var coveredSet = coveredRoots.ToHashSet(StringComparer.Ordinal);
        var observedRoots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in independentRoots.Concat(coveredRoots.OrderBy(value => value.Length)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (observedRoots.Contains(root)) continue;
            ObserveRoot(root);
            if (paths.IsExcluded(root, excluded))
            {
                if (request.IsRuleTrial) yield return new(root, 0, default, "此位置已排除，本次未读取。", Excluded: true,
                    IsDirectory: directories.Any(directory => paths.Same(directory, root)));
                continue;
            }
            var attributes = Attributes(root, out var rootError, out var rootFailure);
            if (rootError is not null)
            {
                yield return new(root, 0, default, rootError,
                    IsDirectory: directories.Any(directory => paths.Same(directory, root))) { FailureKind = rootFailure };
                continue;
            }
            if (LocalSourcePathPolicy.RequiresRecall(attributes))
            {
                yield return new(root, 0, default, "此位置尚未在本机完整可用，未检查。",
                    IsDirectory: (attributes & FileAttributes.Directory) != 0);
                continue;
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                yield return new(root, 0, default, "已跳过链接位置。", Excluded: true,
                    IsDirectory: (attributes & FileAttributes.Directory) != 0);
                continue;
            }
            if ((attributes & FileAttributes.Directory) == 0)
            {
                if (request.Target != SearchTarget.Folders)
                {
                    var file = ResourceValue(root, request, nameMatcher, folderFilter, cancellationToken, recentFolder: recentFolder, extensions: extensions);
                    if (file is not null) yield return file;
                }
                if (includeArchives && ArchiveFormatRoute.IsDiscoverable(root)) yield return ArchiveCandidate(root, cancellationToken);
                if (includeMail && IsMail(root)) yield return MailCandidate(root, cancellationToken);
                continue;
            }

            // Keep one enumerator per depth rather than storing all descendant paths in memory.
            var stack = new Stack<DirectoryFrame>();
            var rootCandidate = coveredSet.Contains(root) && includeDirectories
                ? ResourceValue(root, request, nameMatcher, folderFilter, cancellationToken, true, recentFolder, extensions) : null;
            var rootFrame = Frame(root, request.Target == SearchTarget.Folders && !includeArchives && !includeMail,
                out var enumerationError, out var enumerationFailure, rootCandidate);
            if (rootFrame is null)
            {
                yield return new(root, 0, default, enumerationError, IsDirectory: true) { FailureKind = enumerationFailure };
                continue;
            }
            stack.Push(rootFrame);
            try
            {
                while (stack.TryPeek(out var frame))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string? child = null;
                    FileAttributes enumeratedAttributes = 0;
                    string? error = null;
                    ContentReadFailureKind? enumerationKind = null;
                    var hasNext = false;
                    try
                    {
                        hasNext = frame.Entries.MoveNext();
                        if (hasNext) { child = frame.Entries.Current.Path; enumeratedAttributes = frame.Entries.Current.Attributes; }
                    }
                    catch (Exception failure) when (IsPathFailure(failure)) { error = PathFailureMessage(failure); enumerationKind = PathFailureKind(failure); }
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!hasNext)
                    {
                        stack.Pop().Entries.Dispose();
                        if (error is not null) yield return new(frame.Path, 0, default, error, IsDirectory: true) { FailureKind = enumerationKind };
                        else if (frame.Candidate is not null) yield return frame.Candidate;
                        continue;
                    }
                    if (child is null) continue;
                    ObserveRoot(child);
                    if (paths.IsExcluded(child, excluded)) continue;
                    // This bit has recall-on-open meaning only in directory enumeration results.
                    if (((uint)enumeratedAttributes & 0x00040000) != 0)
                    {
                        yield return new(child, 0, default, "此位置尚未在本机完整可用，未检查。",
                            IsDirectory: (enumeratedAttributes & FileAttributes.Directory) != 0);
                        continue;
                    }
                    var childAttributes = Attributes(child, out var childError, out var childFailure);
                    if (childError is not null)
                    {
                        // Keep the kind observed during enumeration when a later metadata read fails.
                        yield return new(child, 0, default, childError,
                            IsDirectory: (enumeratedAttributes & FileAttributes.Directory) != 0 || request.Target == SearchTarget.Folders)
                            { FailureKind = childFailure };
                        continue;
                    }
                    if (LocalSourcePathPolicy.RequiresRecall(childAttributes))
                    {
                        yield return new(child, 0, default, "此位置尚未在本机完整可用，未检查。",
                            IsDirectory: (childAttributes & FileAttributes.Directory) != 0);
                        continue;
                    }
                    if ((childAttributes & FileAttributes.ReparsePoint) != 0)
                    {
                        yield return new(child, 0, default, "已跳过链接位置。", Excluded: true,
                            IsDirectory: (childAttributes & FileAttributes.Directory) != 0);
                        continue;
                    }
                    if ((childAttributes & FileAttributes.Directory) != 0)
                    {
                        var candidate = includeDirectories ? ResourceValue(child, request, nameMatcher, folderFilter, cancellationToken, true, recentFolder, extensions) : null;
                        if (!request.IncludeSubfolders)
                        {
                            if (candidate is not null) yield return candidate;
                            continue;
                        }
                        if (stack.Count >= 256)
                        {
                            // Seeing the directory is not the same as traversing it. If the user
                            // selected it explicitly, let its own root receive a fresh depth budget.
                            ForgetObservedRoot(child);
                            yield return new(child, 0, default, "目录层级超过安全读取限制。", IsDirectory: true);
                        }
                        else
                        {
                            var childFrame = Frame(child, request.Target == SearchTarget.Folders && !includeArchives && !includeMail, out var childEnumerationError, out var childEnumerationFailure, candidate);
                            if (childFrame is null) yield return new(child, 0, default, childEnumerationError, IsDirectory: true) { FailureKind = childEnumerationFailure };
                            else stack.Push(childFrame);
                        }
                        continue;
                    }
                    if (request.Target != SearchTarget.Folders)
                    {
                        var file = ResourceValue(child, request, nameMatcher, folderFilter, cancellationToken, recentFolder: recentFolder, extensions: extensions);
                        if (file is not null) yield return file;
                    }
                    if (includeArchives && ArchiveFormatRoute.IsDiscoverable(child)) yield return ArchiveCandidate(child, cancellationToken);
                    if (includeMail && IsMail(child)) yield return MailCandidate(child, cancellationToken);
                }
            }
            finally
            {
                while (stack.TryPop(out var frame)) frame.Entries.Dispose();
            }
        }

        void ObserveRoot(string path)
        {
            if (!coveredBySpelling.TryGetValue(path, out var candidates)) return;
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (paths.Same(path, candidate)) observedRoots.Add(candidate);
            }
        }

        void ForgetObservedRoot(string path)
        {
            if (!coveredBySpelling.TryGetValue(path, out var candidates)) return;
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (paths.Same(path, candidate)) observedRoots.Remove(candidate);
            }
        }

        void ValidateInputs(string[] inputs, List<string> valid)
        {
            foreach (var input in inputs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { valid.Add(LocalSourcePathPolicy.ValidateEnumerated(input)); }
                catch (Exception error) when (error is ArgumentException || IsPathFailure(error))
                {
                    validationErrors.Add(new(input, 0, default, error is ArgumentException
                        ? "这个位置不可用，请重新选择文件或文件夹。" : PathFailureMessage(error)) { FailureKind = PathFailureKind(error) });
                }
            }
        }
    }

    public async IAsyncEnumerable<DiscoveredResource> EnumerateMembersAsync(ScanRequest request,
        IReadOnlyList<ResultScopeMember> members, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(members);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.ResultScope is null || request.Roots.Length != 0 || members.Count > ResultScopeContract.BatchSize)
            throw new ArgumentException("结果范围无效。");
        if (members.Any(member => member is null)) throw new ArgumentException("结果范围成员无效。");
        ValidateFileConditions(request);
        if (request.NameCondition is not null && !string.IsNullOrEmpty(request.NameContains))
            throw new ArgumentException("请只使用一组名称条件。", nameof(request));
        var matcher = request.NameCondition is null ? null : NameConditions.Compile(request.NameCondition, request.MatchCase,
            request.NameScope == FileNameScope.FullPath);
        var folderFilter = new FolderPathFilterPredicate(request.FolderFilter);
        var recentFolder = request.FolderFilter is null ? null : new LastFolderFilter(folderFilter.Matches);
        var extensions = request.Extensions.Length == 0 ? null :
            request.Extensions.Select(NormalizeExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var paths = new WindowsPathSemantics();
        string[] excluded;
        try { excluded = request.ExcludedRoots.Select(LocalSourcePathPolicy.ValidateEnumerated).Select(paths.Normalize).ToArray(); }
        catch (Exception error) when (error is ArgumentException || IsPathFailure(error)) { throw new InvalidExclusionPathException(); }
        var includeDirectories = IncludesDirectories(request);
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var member in members)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (member is null) throw new ArgumentException("结果范围成员无效。");
            if (member.MailAttachment is { } attachment)
            {
                var mail = MailAttachmentContract.Copy(attachment);
                if (member.IsDirectory || member.ArchiveMember is not null || member.Path != mail.MessagePath ||
                    member.ItemId != MailAttachmentContract.ResultId(mail)) throw new InvalidDataException("结果范围的邮件附件无效。");
                var excludedMail = false;
                string? mailError = null;
                ContentReadFailureKind? mailFailure = null;
                try { excludedMail = paths.IsExcluded(paths.Normalize(validateScopeMember(mail.MessagePath)), excluded); }
                catch (Exception error) when (error is ArgumentException || IsPathFailure(error))
                { mailError = error is ArgumentException ? "原结果位置不可用。" : PathFailureMessage(error); mailFailure = PathFailureKind(error); }
                cancellationToken.ThrowIfCancellationRequested();
                if (mailError is not null || !excludedMail || request.IsRuleTrial)
                    yield return new DiscoveredResource(mail.MessagePath, mail.DecodedSize, default,
                        mailError ?? (excludedMail ? "此位置已排除，本次未读取。" : null), Excluded: excludedMail) { MailAttachment = mail, FailureKind = mailFailure };
                continue;
            }
            if (member.ArchiveMember is { } archive)
            {
                archive = ArchiveMemberContract.Copy(archive);
                if (member.IsDirectory || member.Path != archive.ContainerPath || member.ItemId != ArchiveMemberContract.ResultId(archive))
                    throw new InvalidDataException("结果范围的压缩包成员无效。");
                var excludedArchive = false;
                string? archiveError = null;
                ContentReadFailureKind? archiveFailure = null;
                try
                {
                    var local = validateScopeMember(archive.ContainerPath);
                    excludedArchive = paths.IsExcluded(paths.Normalize(local), excluded);
                }
                catch (Exception error) when (error is ArgumentException || IsPathFailure(error))
                { archiveError = error is ArgumentException ? "原结果位置不可用。" : PathFailureMessage(error); archiveFailure = PathFailureKind(error); }
                cancellationToken.ThrowIfCancellationRequested();
                if (archiveError is not null || !excludedArchive || request.IsRuleTrial)
                    yield return new(archive.ContainerPath, archive.UncompressedSize, default,
                        archiveError ?? (excludedArchive ? "此位置已排除，本次未读取。" : null), Excluded: excludedArchive, ArchiveMember: archive) { FailureKind = archiveFailure };
                continue;
            }
            DiscoveredResource? resource;
            try
            {
                var path = paths.Normalize(validateScopeMember(member.Path));
                if (paths.IsExcluded(path, excluded))
                    resource = request.IsRuleTrial ? new(path, 0, default, "此位置已排除，本次未读取。", Excluded: true, IsDirectory: member.IsDirectory) : null;
                else
                {
                    var attributes = Attributes(path, out var error, out var failure);
                    if (error is not null) resource = new(path, 0, default, error, IsDirectory: member.IsDirectory) { FailureKind = failure };
                    else if (UnavailableMember(path, attributes, member.IsDirectory) is { } unavailable) resource = unavailable;
                    else if ((attributes & FileAttributes.ReparsePoint) != 0)
                        resource = new(path, 0, default, "已跳过链接位置。", Excluded: true, IsDirectory: member.IsDirectory);
                    else if (((attributes & FileAttributes.Directory) != 0) != member.IsDirectory)
                        resource = new(path, 0, default, "项目类型已变化，本次未读取。", IsDirectory: member.IsDirectory);
                    else if (member.IsDirectory ? !includeDirectories : request.Target == SearchTarget.Folders) resource = null;
                    else resource = ResourceValue(path, request, matcher, folderFilter, cancellationToken, member.IsDirectory, recentFolder, extensions);
                }
            }
            catch (Exception error) when (error is ArgumentException || IsPathFailure(error))
            { resource = new(member.Path, 0, default, error is ArgumentException ? "原结果位置不可用。" : PathFailureMessage(error), IsDirectory: member.IsDirectory) { FailureKind = PathFailureKind(error) }; }
            cancellationToken.ThrowIfCancellationRequested();
            if (resource is not null) yield return resource;
        }
    }

    internal static DiscoveredResource? UnavailableMember(string path, FileAttributes attributes, bool isDirectory) =>
        LocalSourcePathPolicy.RequiresRecall(attributes)
            ? new(path, 0, default, "此位置尚未在本机完整可用，未检查。", IsDirectory: isDirectory)
            : null;

    private static bool IncludesDirectories(ScanRequest request) =>
        !request.RequireContentAndAnyRule && request.Target != SearchTarget.Files && request.MinimumBytes is null && request.MaximumBytes is null &&
        request.Extensions.Length == 0 && (request.Content is null && request.SelectedRules.All(rule => rule.NameOnly) ||
            request.RuleRelation == RuleRelation.Any && request.SelectedRules.Any(rule => rule.NameOnly));


    private static bool IsMail(string path) => Path.GetExtension(path) is { } extension &&
        (extension.Equals(".eml", StringComparison.OrdinalIgnoreCase) || extension.Equals(".msg", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".mbox", StringComparison.OrdinalIgnoreCase) || extension.Equals(".pst", StringComparison.OrdinalIgnoreCase));

    private static DiscoveredResource MailCandidate(string path, CancellationToken token) =>
        ArchiveCandidate(path, token) with { ArchiveCandidate = false, MailCandidate = true };

    private static DiscoveredResource ArchiveCandidate(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var file = new FileInfo(path);
            return new(path, file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero), ArchiveCandidate: true)
            { CreatedUtc = new(file.CreationTimeUtc, TimeSpan.Zero), AccessedUtc = new(file.LastAccessTimeUtc, TimeSpan.Zero) };
        }
        catch (Exception error) when (IsPathFailure(error))
        {
            return new(path, 0, default, PathFailureMessage(error), ArchiveCandidate: true) { FailureKind = PathFailureKind(error) };
        }
    }

    private static DiscoveredResource? ResourceValue(string path, ScanRequest request, CompiledNameCondition? nameMatcher,
        FolderPathFilterPredicate folderFilter, CancellationToken cancellationToken, bool isDirectory = false,
        LastFolderFilter? recentFolder = null, HashSet<string>? extensions = null)
    {
        var folder = Path.GetDirectoryName(path) ?? "";
        if (!(recentFolder?.Matches(folder) ?? folderFilter.Matches(folder))) return null;
        var nameScope = request.NameScope == FileNameScope.FullPath ? path : Path.GetFileName(path);
        if (nameMatcher is not null && !nameMatcher.IsMatch(nameScope, Path.GetFileName(path), cancellationToken)) return null;
        var pattern = request.NameScope == FileNameScope.FullPath ? request.NameContains?.Replace('/', Path.DirectorySeparatorChar) : request.NameContains;
        if (pattern is { Length: > 0 } name && !nameScope.Contains(name,
            request.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)) return null;
        if (request.Extensions.Length > 0 && !(extensions?.Contains(Path.GetExtension(path)) ?? request.Extensions.Any(extension => string.Equals(
            Path.GetExtension(path), NormalizeExtension(extension), StringComparison.OrdinalIgnoreCase)))) return null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileSystemInfo file = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            if (isDirectory && !file.Exists) throw new IOException("文件夹已不存在或无法访问。");
            var size = isDirectory ? 0 : ((FileInfo)file).Length;
            var modified = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
            var created = new DateTimeOffset(file.CreationTimeUtc, TimeSpan.Zero);
            var accessed = new DateTimeOffset(file.LastAccessTimeUtc, TimeSpan.Zero);
            var after = request.DateKind == FileDateKind.Modified ? request.ModifiedAfter : request.DateAfter;
            var before = request.DateKind == FileDateKind.Modified ? request.ModifiedBefore : request.DateBefore;
            var date = request.DateKind switch
            {
                FileDateKind.Created when after is not null || before is not null => created,
                FileDateKind.Accessed when after is not null || before is not null => accessed,
                _ => modified
            };
            if (size < request.MinimumBytes || size > request.MaximumBytes ||
                date < after || date > before) return null;
            if (request.RequiredAttributes != 0 || request.ExcludedAttributes != 0)
            {
                var attributes = file.Attributes;
                if (FileAttributeConditions.Match(request.RequiredAttributes, request.ExcludedAttributes,
                    attributes, FileAttributeConditions.Supported) != true) return null;
            }
            return new(path, size, modified, IsDirectory: isDirectory) { CreatedUtc = created, AccessedUtc = accessed };
        }
        catch (Exception error) when (IsPathFailure(error)) { return new(path, 0, default, PathFailureMessage(error), IsDirectory: isDirectory) { FailureKind = PathFailureKind(error) }; }
    }

    private static void ValidateFileConditions(ScanRequest request)
    {
        if (request.LinkedScan is not null)
            throw new NotSupportedException("链接任务需要独立授权发现，不能降级为不跟随链接的普通扫描。");
        _ = FolderPathFilterContract.Copy(request.FolderFilter);
        if (!Enum.IsDefined(request.Target) || request.Extensions is null || request.SelectedRules is null ||
            request.MinimumBytes < 0 || request.MaximumBytes < 0 || request.MinimumBytes > request.MaximumBytes)
            throw new ArgumentException("文件条件范围无效。", nameof(request));
        foreach (var rule in request.SelectedRules)
        {
            if (rule is null) throw new ArgumentException("规则条件无效。", nameof(request));
            if (rule.NameOnly || rule.NameCondition is not null || rule.NameMatchCase || rule.NameScope != FileNameScope.Name)
            {
                RuleTemplates.ValidateRule(RuleTemplates.CopyRule(rule));
                if (rule.NameCondition is not null) _ = NameConditions.Compile(rule.NameCondition, rule.NameMatchCase,
                    rule.NameScope == FileNameScope.FullPath);
            }
        }
        if (request.Target == SearchTarget.Folders && (request.Content is not null || request.SelectedRules.Any(rule => !rule.NameOnly) ||
            request.MinimumBytes is not null || request.MaximumBytes is not null || request.Extensions.Length > 0))
            throw new ArgumentException("仅查找文件夹时不能使用正文、文件大小或扩展名条件。", nameof(request));
        if (!Enum.IsDefined(request.NameScope)) throw new ArgumentException("请选择按名称或完整路径查找。", nameof(request));
        if (!FileDateRange.IsValid(request) ||
            !FileAttributeConditions.IsValid(request.RequiredAttributes, request.ExcludedAttributes))
            throw new ArgumentException("请检查日期和文件属性条件。", nameof(request));
    }

    private static string NormalizeExtension(string value)
    {
        var extension = value.Trim();
        if (extension.StartsWith("*.", StringComparison.Ordinal)) extension = extension[1..];
        return extension.Length == 0 || extension == "." ? "" : extension.StartsWith('.') ? extension : "." + extension;
    }

    private static FileAttributes Attributes(string path, out string? error, out ContentReadFailureKind? kind)
    {
        try { error = null; kind = null; return File.GetAttributes(path); }
        catch (Exception failure) when (IsPathFailure(failure)) { error = PathFailureMessage(failure); kind = PathFailureKind(failure); return default; }
    }

    private static ContentReadFailureKind? PathFailureKind(Exception error) => error switch
    {
        UnauthorizedAccessException or System.Security.SecurityException => ContentReadFailureKind.AccessBlocked,
        FileNotFoundException or DirectoryNotFoundException => ContentReadFailureKind.SourceMissing,
        _ => null
    };

    private static bool IsPathFailure(Exception error) => error is IOException or UnauthorizedAccessException or System.Security.SecurityException;
    private static string PathFailureMessage(Exception error) => error switch
    {
        LocalSourcePathException => error.Message,
        UnauthorizedAccessException or System.Security.SecurityException => "没有权限读取这个位置，请检查文件夹权限。",
        FileNotFoundException or DirectoryNotFoundException => "文件或文件夹已不存在，请重新选择。",
        PathTooLongException => "位置路径过长，无法读取。",
        _ => "这个位置暂时无法读取，请检查设备连接后重试。"
    };
    private DirectoryFrame? Frame(string path, bool directoriesOnly, out string? error, out ContentReadFailureKind? kind, DiscoveredResource? candidate = null)
    {
        try
        {
            error = null;
            kind = null;
            return new(path, enumerate(path, directoriesOnly), candidate);
        }
        catch (Exception failure) when (IsPathFailure(failure)) { error = PathFailureMessage(failure); kind = PathFailureKind(failure); return null; }
    }
    private static IEnumerator<DirectoryEntry> EnumerateEntries(string path, bool directoriesOnly)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0, RecurseSubdirectories = false };
        var entries = new FileSystemEnumerable<DirectoryEntry>(path,
            (ref FileSystemEntry entry) => new(entry.ToFullPath(), entry.Attributes), options);
        if (directoriesOnly) entries.ShouldIncludePredicate = (ref FileSystemEntry entry) => entry.IsDirectory;
        return entries.GetEnumerator();
    }
    private sealed record DirectoryFrame(string Path, IEnumerator<DirectoryEntry> Entries, DiscoveredResource? Candidate);
}
