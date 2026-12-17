using Search.Contracts;

namespace Search.Application;

// Optional read capability. No import, result mutation or file operation is exposed.
public interface IScanComparisonStore
{
    ScanComparisonPage QueryComparison(ScanComparisonQuery request, CancellationToken cancellationToken = default);
}

