using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResultFilterRange(long? MinimumBytes = null, long? MaximumBytes = null,
    long? ModifiedFromTicks = null, long? ModifiedThroughTicks = null,
    long? MinimumHits = null, long? MaximumHits = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? CreatedFromTicks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? CreatedThroughTicks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? AccessedFromTicks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? AccessedThroughTicks { get; init; }
    [JsonIgnore] public bool HasSize => MinimumBytes.HasValue || MaximumBytes.HasValue;
    [JsonIgnore] public bool HasDate => ModifiedFromTicks.HasValue || ModifiedThroughTicks.HasValue;
    [JsonIgnore] public bool HasCreatedDate => CreatedFromTicks.HasValue || CreatedThroughTicks.HasValue;
    [JsonIgnore] public bool HasAccessedDate => AccessedFromTicks.HasValue || AccessedThroughTicks.HasValue;
    [JsonIgnore] public bool HasHits => MinimumHits.HasValue || MaximumHits.HasValue;

    public static ResultFilterRange? Normalize(ResultFilterRange? value)
    {
        if (value is null || !value.HasSize && !value.HasDate && !value.HasCreatedDate && !value.HasAccessedDate && !value.HasHits) return null;
        if (value.MinimumBytes < 0 || value.MaximumBytes < 0 || value.MinimumBytes > value.MaximumBytes)
            throw new ArgumentException("大小下限不能超过上限，且不能小于零。");
        if (InvalidDate(value.ModifiedFromTicks) || InvalidDate(value.ModifiedThroughTicks) ||
            value.ModifiedFromTicks > value.ModifiedThroughTicks)
            throw new ArgumentException("请填写有效的修改日期范围，起始日期不能晚于截止日期。");
        if (InvalidDate(value.CreatedFromTicks) || InvalidDate(value.CreatedThroughTicks) || value.CreatedFromTicks > value.CreatedThroughTicks)
            throw new ArgumentException("请填写有效的创建日期范围，起始日期不能晚于截止日期。");
        if (InvalidDate(value.AccessedFromTicks) || InvalidDate(value.AccessedThroughTicks) || value.AccessedFromTicks > value.AccessedThroughTicks)
            throw new ArgumentException("请填写有效的访问日期范围，起始日期不能晚于截止日期。");
        if (value.MinimumHits < 0 || value.MaximumHits < 0 || value.MinimumHits > value.MaximumHits)
            throw new ArgumentException("命中次数下限不能超过上限，且不能小于零。");
        return value;
    }

    private static bool InvalidDate(long? value) => value < 0 || value > DateTimeOffset.MaxValue.UtcTicks;
}
