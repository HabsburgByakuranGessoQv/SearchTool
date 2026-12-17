using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed class IncompatibleStoreException : InvalidOperationException
{
    public IncompatibleStoreException() : base(HostStartupFailure.IncompatibleStoreMessage) { }
}
