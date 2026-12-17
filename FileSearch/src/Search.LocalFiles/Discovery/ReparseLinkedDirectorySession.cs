using System.Text.Json;

namespace Search.Infrastructure.Discovery;

internal static class ReparseLinkedDirectorySession
{
    internal static (string Scope, string Link, string Relative, string Alias) ValidateOpen(ReparseWorkerFrame frame)
    {
        if (frame.Command != "linked-directory-open" || frame.Sequence != 0) throw ReparseWorkerFrames.Invalid();
        ReparseWorkerFrames.Shape(frame.Payload, "Scope", "Link", "Relative");
        var scope = frame.Payload.GetProperty("Scope").GetString() ?? throw ReparseWorkerFrames.Invalid();
        var link = frame.Payload.GetProperty("Link").GetString() ?? throw ReparseWorkerFrames.Invalid();
        var relative = frame.Payload.GetProperty("Relative").GetString() ?? throw ReparseWorkerFrames.Invalid();
        _ = ReparseSourceSpelling.Components(scope, allowRoot: true); _ = ReparseSourceSpelling.Components(link);
        if (!ReparseSourceSpelling.IsDescendant(scope, link)) throw ReparseWorkerFrames.Invalid();
        var alias = relative.Length == 0 ? link : ReparseTargetScope.AuthorizedDirectory.DescendantPath(link, relative);
        return (scope, link, relative, alias);
    }

    internal static void Run(ReparseWorkerFrame first, Stream input, Stream output)
    {
        var paths = ValidateOpen(first);
        using var lease = ReparseLinkedDirectoryLease.Open(paths.Scope, paths.Link, paths.Relative);
        var identity = lease.Identity;
        var linkIdentity = lease.LinkIdentity; var targetIdentity = lease.TargetIdentity;
        ReparseWorkerFrames.Write(output, first.Session, 0, "directory-opened", new
        { paths.Scope, Directory = paths.Alias, identity.Volume, identity.Low, identity.High,
            LinkVolume = linkIdentity.Volume, LinkLow = linkIdentity.Low, LinkHigh = linkIdentity.High,
            TargetVolume = targetIdentity.Volume, TargetLow = targetIdentity.Low, TargetHigh = targetIdentity.High });
        var ended = false;
        for (var sequence = 1; sequence <= 4098; sequence++)
        {
            var request = ReparseWorkerFrames.Read(input);
            if (request.Session != first.Session || request.Sequence != sequence) throw ReparseWorkerFrames.Invalid();
            ReparseWorkerFrames.Shape(request.Payload);
            if (request.Command == "close")
            {
                lease.Dispose();
                ReparseWorkerFrames.Write(output, first.Session, sequence, "closed", new { }); return;
            }
            if (request.Command != "directory-next" || ended) throw ReparseWorkerFrames.Invalid();
            var entries = lease.ReadPage(); ended = entries is null;
            ReparseWorkerFrames.Write(output, first.Session, sequence, "directory-page", new
            { Complete = ended, Entries = entries ?? Array.Empty<ReparseDirectoryEntry>() });
        }
        throw ReparseWorkerFrames.Invalid();
    }
}
