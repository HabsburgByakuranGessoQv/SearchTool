namespace Search.Contracts;

[Flags]
public enum MatchSource { None = 0, Body = 1, FileName = 2, FolderPath = 4 }

public sealed record MetadataMatchLocation(MatchSource Source, int Offset, int Length, string Word)
{
    public string[] RuleIds { get; init; } = [];
}

public sealed record MetadataMatchEvidence
{
    public MatchSource Sources { get; init; }
    public MetadataMatchLocation[] Locations { get; init; } = [];
}

/// <summary>Validates scan-time path evidence; it never opens a file or treats its offsets as body positions.</summary>
public static class MetadataMatchContract
{
    private const MatchSource MetadataSources = MatchSource.FileName | MatchSource.FolderPath;

    public static MetadataMatchEvidence Copy(MetadataMatchEvidence value, ResultItem item, ScanRequest? request = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(item);
        if (item.ArchiveMember is { } archive)
        {
            var member = ArchiveMemberContract.Copy(archive);
            if (item.Path != member.ContainerPath || item.Size != member.UncompressedSize ||
                item.Id != ArchiveMemberContract.ResultId(member)) throw Invalid();
        }
        if (item.IsDirectory || item.Provider == FileHashContract.Provider || item.FileHashes is not null ||
            !Enum.IsDefined(item.Match) || !Enum.IsDefined(item.Coverage) || item.Coverage == ReadCoverage.Excluded ||
            value.Sources == MatchSource.None || (value.Sources & ~MetadataSources) != 0 ||
            value.Locations is null || value.Locations.Length > 200) throw Invalid();
        Dictionary<string, MatchSource>? allowed = null;
        if (request is not null)
        {
            if (request.SelectedRules is null) throw Invalid();
            allowed = new(StringComparer.Ordinal);
            if (request.Content is { } content) allowed.Add("", Sources(content));
            foreach (var rule in request.SelectedRules)
            {
                if (rule is null || string.IsNullOrWhiteSpace(rule.Id) || !allowed.TryAdd(rule.Id, Sources(rule.Condition))) throw Invalid();
            }
            var union = allowed.Values.Aggregate(MatchSource.None, (current, source) => current | source);
            if ((value.Sources & ~union) != 0) throw Invalid();
        }
        var characters = 0;
        var locations = new MetadataMatchLocation[value.Locations.Length];
        for (var index = 0; index < locations.Length; index++)
        {
            var hit = value.Locations[index];
            if (hit is null || hit.Source is not (MatchSource.FileName or MatchSource.FolderPath) ||
                (value.Sources & hit.Source) == 0 || hit.Offset < 0 || hit.Length is < 1 or > 32768 ||
                hit.Word is null || hit.Word.Length != hit.Length || hit.RuleIds is null || hit.RuleIds.Length is < 1 or > 64 ||
                hit.RuleIds.Any(id => id is null || id.Length > 128 || id.Length != 0 && string.IsNullOrWhiteSpace(id)) ||
                hit.RuleIds.Distinct(StringComparer.Ordinal).Count() != hit.RuleIds.Length) throw Invalid();
            var text = hit.Source == MatchSource.FileName ? item.Name : item.DisplayFolder;
            if (hit.Offset > text.Length - hit.Length || !text.AsSpan(hit.Offset, hit.Length).SequenceEqual(hit.Word.AsSpan()) ||
                allowed is not null && hit.RuleIds.Any(id => !allowed.TryGetValue(id, out var mask) || (mask & hit.Source) == 0)) throw Invalid();
            characters += hit.Word.Length + hit.RuleIds.Sum(id => id.Length);
            if (characters > 32768) throw Invalid();
            locations[index] = hit with { RuleIds = hit.RuleIds.ToArray() };
        }
        return value with { Locations = locations };
    }

    public static MatchSource Sources(RuleCondition condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        if (condition.Type == ConditionType.FileHash) return MatchSource.None;
        return (condition.IncludeFileName ? MatchSource.FileName : MatchSource.None) |
            (condition.IncludeFolderPath ? MatchSource.FolderPath : MatchSource.None);
    }

    private static ArgumentException Invalid() => new("文件名或所在位置的匹配依据无效，请重新检查文件。");
}
