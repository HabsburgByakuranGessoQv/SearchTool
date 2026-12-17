using Search.Contracts;
using Search.Engine;

namespace Search.Application;

internal enum ArchiveEntryDecision { Exclude, Include, NeedsReview }
internal readonly record struct ArchiveEntrySelection(ArchiveEntryDecision Decision, string? Reason = null, bool BodyUnavailable = false);

// Conditions here use member labels and metadata, never filesystem resolution.
internal sealed class ArchiveEntryFilter
{
    private readonly ScanRequest request;
    private readonly CompiledNameCondition? nameCondition;
    private readonly FolderPathFilterPredicate folderFilter;
    private readonly HashSet<string> extensions;
    private readonly bool includeDirectories, needsBody, needsDate, needsAttributes;

    internal ArchiveEntryFilter(ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.NameScope) || !Enum.IsDefined(request.Target) || request.Extensions is null ||
            request.NameCondition is not null && !string.IsNullOrEmpty(request.NameContains) ||
            request.MinimumBytes < 0 || request.MaximumBytes < 0 || request.MinimumBytes > request.MaximumBytes ||
            !FileAttributeConditions.IsValid(request.RequiredAttributes, request.ExcludedAttributes))
            throw new ArgumentException("压缩包查找条件无效。", nameof(request));
        this.request = RequestSnapshot.Copy(request);
        request = this.request;
        folderFilter = new(request.FolderFilter);
        nameCondition = request.NameCondition is null ? null : NameConditions.Compile(request.NameCondition,
            request.MatchCase, request.NameScope == FileNameScope.FullPath);
        extensions = request.Extensions.Select(NormalizeExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        includeDirectories = !request.RequireContentAndAnyRule && request.Target != SearchTarget.Files && request.MinimumBytes is null && request.MaximumBytes is null &&
            extensions.Count == 0 && (request.Content is null && request.SelectedRules.All(rule => rule.NameOnly) ||
                request.RuleRelation == RuleRelation.Any && request.SelectedRules.Any(rule => rule.NameOnly));
        needsBody = request.Content is not null || request.SelectedRules.Any(rule => !rule.NameOnly);
        needsDate = request.ModifiedAfter is not null || request.ModifiedBefore is not null || request.DateAfter is not null ||
            request.DateBefore is not null || request.RecentDays is not null || request.DatePeriod is not null || request.CustomDateRange is not null;
        needsAttributes = request.RequiredAttributes != 0 || request.ExcludedAttributes != 0;
    }

    internal ArchiveEntrySelection Select(string containerPath, ArchiveEntryInfo entry, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerPath);
        ArgumentNullException.ThrowIfNull(entry);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(entry.Name) || entry.Size < -1 || entry.Index < 0)
            throw new ArgumentException("压缩包成员信息无效。", nameof(entry));
        if (entry.IsDirectory && !includeDirectories || !entry.IsDirectory && request.Target == SearchTarget.Folders)
            return new(ArchiveEntryDecision.Exclude);

        if (entry.Size >= 0 && (entry.Size < request.MinimumBytes || entry.Size > request.MaximumBytes))
            return new(ArchiveEntryDecision.Exclude);
        var spelling = entry.Name.Replace('/', '\\');
        if (entry.IsDirectory) spelling = spelling.TrimEnd('\\');
        var separator = spelling.LastIndexOf('\\');
        var name = spelling[(separator + 1)..];
        var fullName = containerPath + "\\" + spelling;
        if (entry.NameUncertain)
            return new(ArchiveEntryDecision.NeedsReview, "压缩包内名称无法确认。");
        var folder = separator < 0 ? containerPath : containerPath + "\\" + spelling[..separator];
        if (!folderFilter.Matches(folder)) return new(ArchiveEntryDecision.Exclude);
        var scope = request.NameScope == FileNameScope.FullPath ? fullName : name;
        if (nameCondition is not null && !nameCondition.IsMatch(scope, name, token))
            return new(ArchiveEntryDecision.Exclude);
        var contains = request.NameScope == FileNameScope.FullPath
            ? request.NameContains?.Replace('/', '\\') : request.NameContains;
        if (contains is { Length: > 0 } text && !scope.Contains(text,
            request.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            return new(ArchiveEntryDecision.Exclude);
        if (!entry.IsDirectory && extensions.Count > 0 &&
            !extensions.Contains(Path.GetExtension(name)))
            return new(ArchiveEntryDecision.Exclude);
        if (entry.Size < 0) return new(ArchiveEntryDecision.NeedsReview, "压缩包内文件大小无法确认。");
        if (entry.IsDirectory) return new(ArchiveEntryDecision.NeedsReview, "压缩包内文件夹暂不能检查。");
        if (needsDate)
        {
            var date = request.DateKind switch
            {
                FileDateKind.Modified => entry.ModifiedUtc,
                FileDateKind.Created => entry.CreatedUtc,
                FileDateKind.Accessed => entry.AccessedUtc,
                _ => null
            };
            if (date is null) return new(ArchiveEntryDecision.NeedsReview, "压缩包内文件日期尚无法确认。");
            var after = request.DateKind == FileDateKind.Modified ? request.ModifiedAfter : request.DateAfter;
            var before = request.DateKind == FileDateKind.Modified ? request.ModifiedBefore : request.DateBefore;
            if (date < after || date > before) return new(ArchiveEntryDecision.Exclude);
        }
        if (needsAttributes)
        {
            if (entry.DosAttributes is not { } attributes)
                return new(ArchiveEntryDecision.NeedsReview, "压缩包内文件属性尚无法确认。");
            if ((attributes & ~FileAttributeConditions.DosMetadata) != 0)
                throw new ArgumentException("压缩包内文件属性无效。");
            // ZIP compression/passwords do not establish NTFS compression, EFS or sparse-file attributes.
            var matches = FileAttributeConditions.Match(request.RequiredAttributes, request.ExcludedAttributes,
                attributes, FileAttributeConditions.DosMetadata);
            if (matches == false) return new(ArchiveEntryDecision.Exclude);
            if (matches is null) return new(ArchiveEntryDecision.NeedsReview, "压缩包内文件的文件系统属性尚无法确认。");
        }
        if (entry.IsLink) return new(ArchiveEntryDecision.NeedsReview, "压缩包内链接或特殊文件未读取。");
        if (entry.IsEncrypted && needsBody)
            return new(ArchiveEntryDecision.NeedsReview, "压缩包内文件需要密码。", BodyUnavailable: true);
        return new(ArchiveEntryDecision.Include);
    }

    private static string NormalizeExtension(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var extension = value.Trim();
        if (extension.StartsWith("*.", StringComparison.Ordinal)) extension = extension[1..];
        return extension.Length == 0 || extension == "." ? "" : extension.StartsWith('.') ? extension : "." + extension;
    }
}
