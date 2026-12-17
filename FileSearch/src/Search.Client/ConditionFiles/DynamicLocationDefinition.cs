using System.Text.Json.Serialization;
using Search.Contracts;

namespace Search.Client.ConditionFiles;

internal sealed record DynamicLocationDefinition([property: JsonRequired] bool Enabled, [property: JsonRequired] string[] Sources)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DynamicSegmentedLocation? Segmented { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public FolderExpressionMode FolderMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DynamicMixedLocation? Mixed { get; init; }
    internal static DynamicLocationDefinition Empty => new(false, []);
    internal bool IsEmpty => !Enabled && Sources.Length == 0 && Segmented is null && Mixed is null && FolderMode == FolderExpressionMode.PlainText;
    internal static DynamicLocationDefinition Copy(DynamicLocationDefinition? value)
    {
        if (value is null || value.Sources is null || value.Sources.Length > LocationListReader.MaximumSources)
            throw new ArgumentException("动态位置清单定义无效或超过32份。");
        if (!Enum.IsDefined(value.FolderMode)) throw new ArgumentException("动态清单目录表达式模式无效。");
        var paths = value.Sources.Select(ScanPathInput.ConcretePath).Distinct(StringComparer.Ordinal).ToArray();
        if (value.Enabled && paths.Length == 0) throw new ArgumentException("启用动态清单前请添加清单文件。");
        return new(value.Enabled, paths) { Segmented = DynamicSegmentedLocation.Copy(value.Segmented), FolderMode = value.FolderMode,
            Mixed = DynamicMixedLocation.Copy(value.Mixed, value.FolderMode) };
    }
}

