using Microsoft.Data.Sqlite;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private ResultAnnotationFilter? ResolveAnnotationFilter(ResultAnnotationFilter? value, CursorState? cursor)
    {
        var filter = ResultAnnotationFilters.Copy(value);
        if (filter is null)
        {
            if (cursor?.AnnotationBoundary is not null) throw new ArgumentException("标记筛选已变化，请重新读取。");
            return null;
        }
        if (cursor is not null && (cursor.AnnotationBoundary is null ||
            filter.Boundary is { } fixedBoundary && fixedBoundary != cursor.AnnotationBoundary))
            throw new ArgumentException("标记翻页范围已变化，请重新读取。");
        var current = ReadAnnotationBoundary(queryConnection);
        var boundary = filter.Boundary ?? cursor?.AnnotationBoundary ?? current;
        if (boundary < 0 || boundary > current) throw new ArgumentException("标记筛选范围尚不存在，请重新读取。");
        return filter with { Boundary = boundary };
    }

    private static string AnnotationFilterWhere(ResultAnnotationFilter? value, List<(string, object?)> parameters)
    {
        var filter = ResultAnnotationFilters.Copy(value, requireBoundary: true);
        if (filter is null) return "";
        parameters.Add(("$annotationBoundary", filter.Boundary!.Value));
        var names = filter.Marks.Select((mark, index) =>
        {
            var name = "$annotationMark" + index;
            parameters.Add((name, (int)mark)); return name;
        }).ToArray();
        // CheckRecord observations are immutable at Seq. New scans/rechecks get
        // another Seq and do not inherit marks. Revisions after the explicit
        // boundary cannot change this selection or a frozen export scope.
        return """
             AND coalesce((
                SELECT a.Mark FROM ResultAnnotationRevision a
                JOIN ResultAnnotationOrder o ON o.CommandId=a.CommandId
                WHERE a.Seq=c.Seq AND o.Ordinal<=$annotationBoundary
                ORDER BY a.Revision DESC LIMIT 1
             ),0) IN(
            """ + string.Join(',', names) + ")";
    }

    private static void ValidateAnnotationFilterBoundary(ResultAnnotationFilter? filter, SqliteConnection database, SqliteTransaction? transaction = null)
    {
        filter = ResultAnnotationFilters.Copy(filter, requireBoundary: true);
        if (filter is not null && filter.Boundary > ReadAnnotationBoundary(database, transaction))
            throw new ArgumentException("标记筛选范围尚不存在，请重新选择。");
    }
}

