using Search.Contracts;

namespace Search.Application;

// Optional user workflow metadata. It never changes scan facts or source files.
public interface IResultAnnotationStore
{
    ResultAnnotationReadResponse ReadAnnotations(ResultAnnotationReadRequest request, CancellationToken cancellationToken = default);
    ResultAnnotationReceipt? GetAnnotationReceipt(Guid commandId, CancellationToken cancellationToken = default);
    ResultAnnotationReceipt ApplyAnnotations(ResultAnnotationMutationRequest request, CancellationToken cancellationToken = default);
    ResultAnnotationReceipt UndoAnnotations(ResultAnnotationUndoRequest request, CancellationToken cancellationToken = default);
}

public sealed class ResultAnnotationConflictException(string message) : InvalidOperationException(message);

