namespace Search.Application;

// A retained authorization resource must remain valid until all admitted work
// and output have drained. A failed disposal is an uncertain release.
internal interface IMcpAuthorizationScope : IDisposable
{
    void Verify();
}
