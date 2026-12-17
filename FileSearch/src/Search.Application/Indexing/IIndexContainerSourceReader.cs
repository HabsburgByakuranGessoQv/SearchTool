using Search.Contracts;

namespace Search.Application.Indexing;

// The container adapter returns only after all selected member callbacks,
// parent identity checks and reader cleanup have completed.
internal interface IIndexContainerSourceReader
{
    bool SupportsArchives { get; }
    bool SupportsMail { get; }
    Task<IndexSourceEntry[]> ReadAsync(DiscoveredResource container, BodyIndexDefinition definition,
        IndexTextLimits textLimits, BodyIndexBuildBudget remaining, CancellationToken token);
}

