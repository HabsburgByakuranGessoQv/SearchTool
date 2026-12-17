namespace Search.Application;

// Only application-authored capability messages are exposed to the desktop.
public sealed class ScanCapabilityException : NotSupportedException
{
    internal ScanCapabilityException(string message) : base(message) { }
}
