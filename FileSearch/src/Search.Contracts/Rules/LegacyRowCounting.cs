using System.Text.Json.Serialization;

namespace Search.Contracts;

/// <summary>
/// Versioned identity of physical word-list rows. The executable rows are the root's
/// children, never a second copy of the original text or a reference to an external file.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LegacyRowCounting
{
    public const int CurrentVersion = 1;
    public const int MaximumRows = 512;
    public const string SnapshotCleanupWarning = "临时加密快照未能确认清理，请检查系统临时目录。";

    [JsonRequired]
    public int Version { get; init; } = CurrentVersion;
    [JsonRequired]
    public int[] Lines { get; init; } = [];

    public static LegacyRowCounting? Copy(RuleCondition condition, int depth = 1)
    {
        ArgumentNullException.ThrowIfNull(condition);
        if (condition.Type != ConditionType.LegacyMatchedRows)
        {
            if (condition.LegacyRows is not null) throw Invalid();
            return null;
        }
        if (depth != 1 || condition.LegacyRows is not { Version: CurrentVersion } rows ||
            rows.Lines is not { Length: >= 1 and <= MaximumRows } || condition.Children is null ||
            condition.Children.Length != rows.Lines.Length || condition.Children.Any(child => child is null) ||
            condition.Words is not { Length: 0 } || condition.WholeWords || condition.WordList is not null ||
            condition.WordListSource is not null || condition.FileHash is not null || condition.FuzzyText is not null ||
            condition.BodyLines?.IsValid() == false || condition.MaximumGap is not null ||
            (condition.BodyLines is not null || condition.BodyLineByLine) && (condition.IncludeFileName || condition.IncludeFolderPath) ||
            condition.SeparateNearTerms || condition.LegacyLineLength is not null || condition.LineRange is not null ||
            condition.VisualPattern is not null) throw Invalid();
        var previous = 0;
        foreach (var line in rows.Lines)
        {
            if (line <= previous) throw Invalid();
            previous = line;
        }
        // These are frozen executable rows, not templates that can re-read a word-list
        // file later. Bound this walk independently because client previews also call it.
        var pending = new Stack<(RuleCondition Row, int Depth)>();
        foreach (var child in condition.Children) pending.Push((child, 2));
        var nodes = 1;
        while (pending.TryPop(out var item))
        {
            var row = item.Row;
            if (row is null || item.Depth > 64 || ++nodes > 2048 || row.Children is null ||
                row.Children.Length > 2048 || row.Words is null || row.Words.Length > 4096 ||
                row.Type is not (ConditionType.Words or ConditionType.All or ConditionType.Any or ConditionType.Not or
                    ConditionType.FuzzyText or ConditionType.LegacyWordPattern or ConditionType.Near or ConditionType.LineRange or ConditionType.VisualPattern) ||
                row.WordList is not null || row.WordListSource is not null || row.FileHash is not null || row.LegacyRows is not null ||
                row.IncludeFileName || row.IncludeFolderPath || row.BodyLines is not null || row.BodyLineByLine)
                throw Invalid();
            if (nodes + pending.Count + row.Children.Length > 2048) throw Invalid();
            foreach (var child in row.Children) pending.Push((child, item.Depth + 1));
        }
        return rows with { Lines = rows.Lines.ToArray() };
    }

    private static ArgumentException Invalid() => new("旧词表逐行计数结构或版本无效，请检查条件后重新导入。");
}
