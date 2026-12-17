using System.Text.Json.Serialization;

namespace Search.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResultAnnotationFilter(
    [property: JsonRequired] ResultProcessingMark[] Marks,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Boundary = null);

public static class ResultAnnotationFilters
{
    public static ResultAnnotationFilter? Copy(ResultAnnotationFilter? value, bool requireBoundary = false)
    {
        if (value is null) return null;
        if (value.Marks is null || value.Marks.Length is < 1 or > 4 || value.Marks.Any(mark => !Enum.IsDefined(mark)) ||
            value.Marks.Distinct().Count() != value.Marks.Length || value.Boundary is < 0 ||
            requireBoundary && value.Boundary is null)
            throw new ArgumentException("处理标记筛选或其固定范围无效，请重新选择。");
        return value with { Marks = value.Marks.Order().ToArray() };
    }

    public static bool ResponseMatches(ResultAnnotationFilter? filter, long? boundary) =>
        filter is null ? boundary is null : boundary is >= 0 && (filter.Boundary is null || filter.Boundary == boundary);
}

