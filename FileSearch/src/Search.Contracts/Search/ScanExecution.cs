using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Search.Contracts;

public enum ScanPerformanceMode { Balanced, LowResource, HighThroughput }
public enum ScanExecutionPriority { Normal, Low, Elevated }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ScanExecutionSettings
{
    public ScanPerformanceMode Mode { get; init; }
    public int ParallelFiles { get; init; } = 4;
    public ScanExecutionPriority Priority { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CpuLimitPercent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ReadLimitMegabytesPerSecond { get; init; }
}

public static class ScanExecutionContract
{
    public static ScanExecutionSettings Preset(ScanPerformanceMode mode) => mode switch
    {
        ScanPerformanceMode.Balanced => new(),
        ScanPerformanceMode.LowResource => new() { Mode = mode, ParallelFiles = 1, Priority = ScanExecutionPriority.Low },
        ScanPerformanceMode.HighThroughput => new() { Mode = mode, ParallelFiles = 8, Priority = ScanExecutionPriority.Elevated },
        _ => throw Invalid()
    };

    [return: NotNullIfNotNull(nameof(settings))]
    public static ScanExecutionSettings? Copy(ScanExecutionSettings? settings)
    {
        if (settings is null) return null;
        // Freeze the actual settings; a misleading label must not permit a different resource policy.
        if ((settings with { CpuLimitPercent = null, ReadLimitMegabytesPerSecond = null }) != Preset(settings.Mode) ||
            settings.CpuLimitPercent is < 10 or > 100 || settings.ReadLimitMegabytesPerSecond is < 1 or > 1024) throw Invalid();
        return settings with { };
    }

    public static ScanExecutionSettings Resolve(ScanExecutionSettings? settings) => Copy(settings) ?? Preset(ScanPerformanceMode.Balanced);

    private static ArgumentException Invalid() => new("扫描速度设置无效，请重新选择。");
}
