using System.Text.Json.Serialization;

namespace Search.Contracts;

public enum ResultTextField { Name, Folder }
public enum ResultTextRelation { Any, All, Exclude }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResultTextFilter(ResultTextField Field, ResultTextRelation Relation, string[] Terms);

public static class ResultTextFilters
{
    public static ResultTextFilter[]? Copy(ResultTextFilter[]? filters)
    {
        if (filters is null || filters.Length == 0) return null;
        if (filters.Length > 8) throw Invalid();
        var characters = 0;
        var result = new ResultTextFilter[filters.Length];
        for (var index = 0; index < filters.Length; index++)
        {
            var filter = filters[index];
            if (filter is null || !Enum.IsDefined(filter.Field) || !Enum.IsDefined(filter.Relation) ||
                filter.Terms is not { Length: >= 1 and <= 16 }) throw Invalid();
            var terms = new string[filter.Terms.Length];
            for (var term = 0; term < terms.Length; term++)
            {
                var value = filter.Terms[term];
                if (string.IsNullOrEmpty(value) || value.Length > 1024 || value.Contains('\0') || !PreviewLayoutContract.WellFormed(value)) throw Invalid();
                characters = checked(characters + value.Length);
                if (characters > 8192) throw Invalid();
                terms[term] = value.ToUpperInvariant();
            }
            result[index] = filter with { Terms = terms.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() };
        }
        return result;
    }

    private static ArgumentException Invalid() => new("结果文字筛选无效或过长，请检查筛选条件。");
}
