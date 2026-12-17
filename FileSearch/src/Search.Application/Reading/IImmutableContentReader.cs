namespace Search.Application;

/// <summary>An existing immutable body, verified against the actual read before reuse.</summary>
public interface IImmutableContentReader
{
    string? ImmutableContent { get; }
}

/// <summary>Marks a bounded, local text stream eligible for encrypted temporary replay.</summary>
public interface IEncryptedSnapshotEligible
{
    bool AllowEncryptedSnapshot { get; }
}
