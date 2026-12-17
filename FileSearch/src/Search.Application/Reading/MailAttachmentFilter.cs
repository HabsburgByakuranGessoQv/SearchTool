using Search.Contracts;
using Search.Engine;

namespace Search.Application;

internal enum MailAttachmentDecision { Exclude, Include, NeedsReview }
internal readonly record struct MailAttachmentSelection(MailAttachmentDecision Decision, string? Reason = null);

/// <summary>Applies scan filters to attachment facts without treating display labels as local paths.</summary>
internal sealed class MailAttachmentFilter
{
    private readonly ScanRequest request;
    private readonly CompiledNameCondition? nameCondition;
    private readonly FolderPathFilterPredicate folderFilter;
    private readonly HashSet<string> extensions;
    private readonly bool needsDate, needsAttributes;

    internal MailAttachmentFilter(ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.NameScope) || !Enum.IsDefined(request.Target) || request.Extensions is null ||
            request.NameCondition is not null && !string.IsNullOrEmpty(request.NameContains) ||
            request.MinimumBytes < 0 || request.MaximumBytes < 0 || request.MinimumBytes > request.MaximumBytes ||
            !FileAttributeConditions.IsValid(request.RequiredAttributes, request.ExcludedAttributes))
            throw new ArgumentException("邮件附件查找条件无效。", nameof(request));
        this.request = RequestSnapshot.Copy(request);
        request = this.request;
        folderFilter = new(request.FolderFilter);
        nameCondition = request.NameCondition is null ? null : NameConditions.Compile(request.NameCondition,
            request.MatchCase, request.NameScope == FileNameScope.FullPath);
        extensions = request.Extensions.Select(NormalizeExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        needsDate = request.ModifiedAfter is not null || request.ModifiedBefore is not null || request.DateAfter is not null ||
            request.DateBefore is not null || request.RecentDays is not null || request.DatePeriod is not null || request.CustomDateRange is not null;
        needsAttributes = request.RequiredAttributes != 0 || request.ExcludedAttributes != 0;
    }

    internal MailAttachmentSelection Select(MailAttachmentReference reference, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var attachment = MailAttachmentContract.Copy(reference);
        if (request.Target == SearchTarget.Folders || attachment.DecodedSize < request.MinimumBytes || attachment.DecodedSize > request.MaximumBytes)
            return new(MailAttachmentDecision.Exclude);
        (string Name, string Folder, string FullPath) labels;
        try { labels = MailAttachmentContract.Describe(attachment); }
        catch (ArgumentException) { return new(MailAttachmentDecision.NeedsReview, "邮件附件名称无法确认。"); }
        if (!folderFilter.Matches(labels.Folder)) return new(MailAttachmentDecision.Exclude);
        var scope = request.NameScope == FileNameScope.FullPath ? labels.FullPath : labels.Name;
        if (nameCondition is not null && !nameCondition.IsMatch(scope, labels.Name, token)) return new(MailAttachmentDecision.Exclude);
        var contains = request.NameScope == FileNameScope.FullPath ? request.NameContains?.Replace('/', '\\') : request.NameContains;
        if (contains is { Length: > 0 } text && !scope.Contains(text,
            request.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)) return new(MailAttachmentDecision.Exclude);
        if (extensions.Count > 0 && !extensions.Contains(Path.GetExtension(labels.Name)))
            return new(MailAttachmentDecision.Exclude);
        if (needsDate) return new(MailAttachmentDecision.NeedsReview, "邮件附件日期尚无法确认。");
        if (needsAttributes) return new(MailAttachmentDecision.NeedsReview, "邮件附件属性尚无法确认。");
        return new(MailAttachmentDecision.Include);
    }

    private static string NormalizeExtension(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var extension = value.Trim();
        if (extension.StartsWith("*.", StringComparison.Ordinal)) extension = extension[1..];
        return extension.Length == 0 || extension == "." ? "" : extension.StartsWith('.') ? extension : "." + extension;
    }
}
