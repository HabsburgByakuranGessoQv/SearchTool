using Search.Contracts;

namespace Search.Application;

/// <summary>Authorized source producer. Sessions are borrowed only for the callback lifetime.</summary>
public interface ILinkedScanRunner
{
    ILinkedStartAdmission PrepareStart(JobInfo candidate);
    void Retire(string jobId);
    Task RunAsync(string jobId, ScanRequest request, Func<Task> checkpoint, Action revoked,
        Func<DiscoveredResource, Task> ordinary, Func<ContentReadSession, Task> linked, CancellationToken token);
}

public interface ILinkedStartAdmission : IDisposable
{
    void Commit();
}
