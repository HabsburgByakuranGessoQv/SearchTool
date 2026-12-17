namespace Search.Application;

// Only coordinator-authored, user-safe task state messages cross the host boundary.
public sealed class JobStateException : InvalidOperationException
{
    internal JobStateException(string message) : base(message) { }
}
