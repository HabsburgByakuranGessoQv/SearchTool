namespace Search.Infrastructure.Files;

// Internal managed-cleanup evidence only. It is not proof against process
// crashes, unobservable native close failures, or arbitrary in-process code.
internal sealed class McpCleanupUncertainException(Exception? operation, Exception cleanup)
    : InvalidOperationException("文件范围资源释放无法确认。", operation is null ? cleanup : new AggregateException(operation, cleanup));

internal static class McpAcquisitionCleanup
{
    internal static void DisposeAll(IEnumerable<IDisposable> resources, Exception? operation = null)
    {
        List<Exception>? failures = null;
        foreach (var resource in resources)
        {
            try { resource.Dispose(); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        if (failures is null) return;
        var cleanup = new AggregateException(failures);
        var operationScan = operation is null ? default : Search.Infrastructure.Runtime.ReaderFaultPolicy.ScanSessionFault(operation);
        var cleanupScan = Search.Infrastructure.Runtime.ReaderFaultPolicy.ScanSessionFault(cleanup);
        if (operationScan.Fatal is { } operationFatal)
        {
            Search.Infrastructure.Runtime.ReaderFaultPolicy.NoteSessionFault(operationFatal, "ScopeCleanupFailure", cleanup);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(operationFatal).Throw();
        }
        if (cleanupScan.Fatal is { } cleanupFatal)
        {
            if (operation is not null) Search.Infrastructure.Runtime.ReaderFaultPolicy.NoteSessionFault(cleanupFatal, "ScopeOperationFailure", operation);
            Search.Infrastructure.Runtime.ReaderFaultPolicy.NoteSessionFault(cleanupFatal, "ScopeCleanupFailure", cleanup);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFatal).Throw();
        }
        throw new McpCleanupUncertainException(operation, cleanup);
    }
}
