using Search.Contracts;
using Search.Engine;

namespace Search.Application;

/// <summary>Module-local filtering on a completed handle observation; no FileInfo or path reopening.</summary>
public static class LinkedResourceFilter
{
    public static DiscoveredResource? Select(ScanRequest request, LinkedFileSource source,
        LinkedContentMetadata metadata, CancellationToken token)
    {
        LinkedScanSelectionContract.ValidateScope(request); LinkedFileSourceContract.Validate(source); metadata.Validate();
        token.ThrowIfCancellationRequested();
        if (request.LinkedScan is not { } intent || !intent.ScopeRoots.Contains(source.ScopePath, StringComparer.Ordinal) ||
            source.SourceBytes != metadata.Size) throw new InvalidDataException("链接来源与冻结条件不一致。");
        if (request.ExcludedRoots is not { Length: 0 } || request.FolderFilter is not null)
            throw new NotSupportedException("链接排除与目录过滤尚未完成物理目标语义。");
        var path = LinkedFileSourceContract.AliasPath(source);
        var name = Path.GetFileName(path);
        var nameScope = request.NameScope == FileNameScope.FullPath ? path : name;
        if (request.NameCondition is { } condition && !NameConditions.Compile(condition, request.MatchCase,
            request.NameScope == FileNameScope.FullPath).IsMatch(nameScope, name, token)) return null;
        var pattern = request.NameScope == FileNameScope.FullPath ? request.NameContains?.Replace('/', Path.DirectorySeparatorChar) : request.NameContains;
        if (pattern is { Length: > 0 } && !nameScope.Contains(pattern,
            request.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)) return null;
        if (request.Extensions.Length > 0 && !request.Extensions.Any(extension => string.Equals(Path.GetExtension(path),
            Extension(extension), StringComparison.OrdinalIgnoreCase))) return null;
        var after = request.DateKind == FileDateKind.Modified ? request.ModifiedAfter : request.DateAfter;
        var before = request.DateKind == FileDateKind.Modified ? request.ModifiedBefore : request.DateBefore;
        var date = request.DateKind switch
        {
            FileDateKind.Created when after is not null || before is not null => metadata.CreatedUtc,
            FileDateKind.Accessed when after is not null || before is not null => metadata.AccessedUtc,
            _ => metadata.ModifiedUtc
        };
        if (metadata.Size < request.MinimumBytes || metadata.Size > request.MaximumBytes || date < after || date > before) return null;
        if (FileAttributeConditions.Match(request.RequiredAttributes, request.ExcludedAttributes,
            metadata.Attributes, FileAttributeConditions.Supported) != true) return null;
        token.ThrowIfCancellationRequested();
        return new(path, metadata.Size, metadata.ModifiedUtc) { CreatedUtc = metadata.CreatedUtc, AccessedUtc = metadata.AccessedUtc };
    }

    private static string Extension(string value)
    {
        var extension = value.Trim();
        if (extension.StartsWith("*.", StringComparison.Ordinal)) extension = extension[1..];
        return extension.Length == 0 || extension == "." ? "" : extension.StartsWith('.') ? extension : "." + extension;
    }
}
