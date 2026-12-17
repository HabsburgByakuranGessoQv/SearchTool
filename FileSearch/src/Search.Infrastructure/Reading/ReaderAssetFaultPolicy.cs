namespace Search.Infrastructure.Reading;

// Exception inspection is bounded; an incomplete chain is never treated as harmless.
internal static class ReaderAssetFaultPolicy
{
    internal static bool IsFatal(Exception error) => error is OutOfMemoryException or AccessViolationException or StackOverflowException or System.Runtime.InteropServices.SEHException;
    internal static bool IsKnownNonFatal(Exception error) => Scan(error) is { Fatal: null, Incomplete: false };
    internal readonly record struct ScanResult(Exception? Fatal, bool Incomplete);
    internal static ScanResult Scan(params Exception?[] failures)
    {
        var pending = new Stack<Exception>(); var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        foreach (var failure in failures) if (failure is not null) pending.Push(failure);
        while (pending.TryPop(out var current))
        {
            if (seen.Contains(current)) continue;
            if (seen.Count == 64) return new(null, true);
            seen.Add(current);
            if (IsFatal(current)) return new(current, false);
            if (current is AggregateException aggregate)
                foreach (var child in aggregate.InnerExceptions) { if (pending.Count + seen.Count >= 64) return new(null, true); pending.Push(child); }
            else if (current.InnerException is { } inner) { if (pending.Count + seen.Count >= 64) return new(null, true); pending.Push(inner); }
        }
        return new(null, false);
    }
}
