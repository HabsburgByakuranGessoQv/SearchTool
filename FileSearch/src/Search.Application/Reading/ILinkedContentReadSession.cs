using Search.Contracts;

namespace Search.Application;

/// <summary>Identity of a completed, currently authorized linked source, not permission to reopen it.</summary>
public interface ILinkedContentReadSession
{
    LinkedFileSource LinkedSource { get; }
    LinkedContentMetadata? LinkedMetadata { get; }
}
