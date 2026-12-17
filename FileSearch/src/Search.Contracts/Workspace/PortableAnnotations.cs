namespace Search.Contracts;

// Version 2 carries one immutable mark snapshot for every saved observation.
// It is portable evidence, not a command to replace a live annotation journal.
public static class PortableAnnotations
{
    public static void ValidateSession(PortableWorkspaceSession session)
    {
        try
        {
            var filter = ResultAnnotationFilters.Copy(session.Query.AnnotationFilter, requireBoundary: true);
            if (session.AnnotationBoundary is < 0 || filter is not null &&
                (session.AnnotationBoundary is null || filter.Boundary != session.AnnotationBoundary) ||
                session.SelectionKind == ResultScopeKind.All && filter is not null)
                throw new ArgumentException();
        }
        catch (ArgumentException error)
        { throw new InvalidDataException("会话的标记筛选与保存时点不一致。", error); }
    }

    public static void ValidateRecord(PortableWorkspaceResult result, PortableWorkspaceSession session)
    {
        if ((result.Annotation is null) != (session.AnnotationBoundary is null))
            throw new InvalidDataException("会话标记载荷缺失或未声明，不能把未保存当作未标记。");
        ValidateEntry(result, session.AnnotationBoundary);
        if (result.Role == PortableResultRole.Snapshot && session.SelectionKind == ResultScopeKind.Filtered &&
            session.Query.AnnotationFilter is { } filter && !filter.Marks.Contains(result.Annotation?.Annotation?.Mark ?? ResultProcessingMark.None))
            throw new InvalidDataException("会话保存结果不属于声明的标记筛选。");
    }

    public static void ValidateEntry(PortableWorkspaceResult result, long? boundary = null)
    {
        if (result.Annotation is null) return;
        try
        {
            var entry = ResultAnnotationContract.Copy(result.Annotation);
            var item = result.Item;
            if (entry.Key != new ResultAnnotationKey(item.JobId, item.Id, item.Sequence) ||
                entry.SourceIdentity != ResultAnnotationContract.SourceIdentity(item) ||
                !string.Equals(entry.SourceHash, item.SourceHash, StringComparison.OrdinalIgnoreCase) ||
                boundary is { } limit && (limit < 0 || entry.Annotation?.Revision > limit))
                throw new ArgumentException();
        }
        catch (ArgumentException error)
        { throw new InvalidDataException("会话标记对应的观察、来源或修订无法确认。", error); }
    }
}

