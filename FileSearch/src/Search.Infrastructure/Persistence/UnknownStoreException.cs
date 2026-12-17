using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed class UnknownStoreException : InvalidOperationException
{
    public UnknownStoreException() : base(HostStartupFailure.UnknownStoreMessage) { }
}
