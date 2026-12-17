using Search.Contracts;

namespace Search.Application;

// Optional read-only capture capability. Importing it never enables mutations.
public interface IPortableAnnotationSource
{
    long CapturePortableAnnotationBoundary(CancellationToken cancellationToken = default);
    ResultAnnotationReadResponse ReadPortableAnnotations(ResultAnnotationReadRequest request, CancellationToken cancellationToken = default);
}

