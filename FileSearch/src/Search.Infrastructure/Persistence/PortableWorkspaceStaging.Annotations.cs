using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class PortableWorkspaceStaging
{
    private static long? CaptureAnnotationBoundary(PortableSessionExport selection, IPortableResultSource source, CancellationToken token)
    {
        if (!selection.IncludeAnnotations) return null;
        var annotations = source as IPortableAnnotationSource ?? throw Invalid("来源不支持完整标记保存，未省略标记继续保存。");
        var current = annotations.CapturePortableAnnotationBoundary(token);
        var boundary = selection.AnnotationBoundary ?? selection.Query.AnnotationFilter?.Boundary ?? current;
        if (current < 0 || boundary < 0 || boundary > current) throw Invalid("保存时的标记范围尚不存在。");
        return boundary;
    }

    private static PortableWorkspaceResult[] CaptureAnnotations(PortableWorkspaceResult[] records, PortableWorkspaceSession session,
        IPortableResultSource source, CancellationToken token)
    {
        if (records.Any(record => record is null || record.Annotation is not null))
            throw Invalid("原记录来源夹带未核对的标记载荷。");
        if (session.AnnotationBoundary is not { } boundary) return records;
        var annotations = source as IPortableAnnotationSource ?? throw Invalid("来源缺少标记读取能力。");
        var captured = new List<PortableWorkspaceResult>(records.Length);
        foreach (var batch in records.Chunk(ResultAnnotationContract.MaximumReadItems))
        {
            token.ThrowIfCancellationRequested();
            var request = ResultAnnotationContract.Copy(new ResultAnnotationReadRequest(batch.Select(record =>
                new ResultAnnotationKey(record.Item.JobId, record.Item.Id, record.Item.Sequence)).ToArray(), boundary));
            var response = ResultAnnotationContract.Copy(annotations.ReadPortableAnnotations(request, token), request);
            for (var index = 0; index < batch.Length; index++)
            {
                var value = batch[index] with { Annotation = response.Items[index] };
                PortableAnnotations.ValidateRecord(value, session);
                captured.Add(value);
            }
        }
        token.ThrowIfCancellationRequested();
        return captured.ToArray();
    }
}

