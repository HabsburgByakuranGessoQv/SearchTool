namespace Search.Infrastructure.Runtime;

// Preserve the original operation when releasing a reader resource also fails.
internal static class ReaderFaultPolicy
{
    internal readonly record struct SessionFaultScan(Exception? Fatal, bool Incomplete);

    internal static SessionFaultScan ScanSessionFault(Exception error)
    {
        static bool Serious(Exception value) =>
            value is OutOfMemoryException or AccessViolationException or StackOverflowException or System.Runtime.InteropServices.SEHException;
        if (Serious(error)) return new(error, false);
        var pending = new Stack<Exception>();
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Push(error);
        while (pending.TryPop(out var current))
        {
            if (!seen.Add(current)) continue;
            if (seen.Count > 64) return new(null, true);
            if (Serious(current)) return new(current, false);
            if (current is AggregateException aggregate)
            {
                foreach (var child in aggregate.InnerExceptions)
                {
                    if (pending.Count + seen.Count >= 64) return new(null, true);
                    pending.Push(child);
                }
            }
            else if (current.InnerException is { } inner) pending.Push(inner);
        }
        return new(null, false);
    }

    internal static void NoteSessionFault(Exception serious, string key, Exception other)
    {
        try
        {
            serious.Data[key] = serious.Data[key] is Exception previous && !ReferenceEquals(previous, other)
                ? new AggregateException(previous, other) : other;
        }
        catch { }
    }

    internal static void ThrowReadCleanupFailure(Exception? operationFailure, Exception cleanup, CancellationToken token)
    {
        try { cleanup.Data["ReadCleanupFailure"] = true; } catch { }
        var operationScan = operationFailure is null ? default : ScanSessionFault(operationFailure);
        var cleanupScan = ScanSessionFault(cleanup);
        if (operationScan.Fatal is { } operationFatal)
        {
            if (!ReferenceEquals(operationFatal, operationFailure)) NoteSessionFault(operationFatal, "ReadOperationFailure", operationFailure!);
            NoteSessionFault(operationFatal, "ReadCleanupFailure", cleanup);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(operationFatal).Throw();
        }
        if (cleanupScan.Fatal is { } cleanupFatal)
        {
            if (operationFailure is not null) NoteSessionFault(cleanupFatal, "ReadOperationFailure", operationFailure);
            if (!ReferenceEquals(cleanupFatal, cleanup)) NoteSessionFault(cleanupFatal, "ReadCleanupFailure", cleanup);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFatal).Throw();
        }
        if (operationScan.Incomplete || cleanupScan.Incomplete)
            throw new InvalidOperationException("读取及清理故障无法确认。", operationFailure is null ? cleanup : new AggregateException(operationFailure, cleanup));
        if (operationFailure is OperationCanceledException)
        {
            NoteSessionFault(operationFailure, "ReadCleanupFailure", cleanup);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(operationFailure).Throw();
        }
        if (cleanup is OperationCanceledException)
        {
            if (operationFailure is not null) NoteSessionFault(cleanup, "ReadOperationFailure", operationFailure);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanup).Throw();
        }
        if (token.IsCancellationRequested)
        {
            var canceled = new OperationCanceledException(token);
            if (operationFailure is not null) NoteSessionFault(canceled, "ReadOperationFailure", operationFailure);
            NoteSessionFault(canceled, "ReadCleanupFailure", cleanup);
            throw canceled;
        }
        if (operationFailure is not null)
        {
            NoteSessionFault(operationFailure, "ReadCleanupFailure", cleanup);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(operationFailure).Throw();
        }
    }
}
