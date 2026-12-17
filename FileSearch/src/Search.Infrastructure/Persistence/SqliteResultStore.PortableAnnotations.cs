using Search.Application;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore : IPortableAnnotationSource
{
    public long CapturePortableAnnotationBoundary(CancellationToken cancellationToken = default) =>
        QueryRecheckInput(cancellationToken, () => ReadAnnotationBoundary(queryConnection));

    public ResultAnnotationReadResponse ReadPortableAnnotations(ResultAnnotationReadRequest request,
        CancellationToken cancellationToken = default) => ReadAnnotations(request, cancellationToken);
}

