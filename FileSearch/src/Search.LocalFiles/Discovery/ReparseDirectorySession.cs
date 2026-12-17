using System.Text.Json;

namespace Search.Infrastructure.Discovery;

/// <summary>Worker-only directory enumeration. No link following and no Host native calls.</summary>
internal static class ReparseDirectorySession
{
    internal static (string Scope, string Directory) ValidateOpen(ReparseWorkerFrame frame)
    {
        if (frame.Command != "directory-open" || frame.Sequence != 0) throw ReparseWorkerFrames.Invalid();
        ReparseWorkerFrames.Shape(frame.Payload, "Scope", "Directory");
        var scope = frame.Payload.GetProperty("Scope").GetString() ?? throw ReparseWorkerFrames.Invalid();
        var directory = frame.Payload.GetProperty("Directory").GetString() ?? throw ReparseWorkerFrames.Invalid();
        _ = ReparseSourceSpelling.Components(scope, allowRoot: true); _ = ReparseSourceSpelling.Components(directory, allowRoot: true);
        if (directory != scope && !ReparseSourceSpelling.IsDescendant(scope, directory)) throw ReparseWorkerFrames.Invalid();
        return (scope, directory);
    }

    internal static void Run(ReparseWorkerFrame first, Stream input, Stream output)
    {
        var paths = ValidateOpen(first);
        using var anchor = ReparseSourceLease.AcquireDirectory(paths.Scope, default);
        ReparseSourceLease? directory = ReparseSourceLease.AcquireDirectory(paths.Directory, default);
        try
        {
            Verify();
            var identity = directory.Identity;
            ReparseWorkerFrames.Write(output, first.Session, 0, "directory-opened", new
            { paths.Scope, paths.Directory, identity.Volume, identity.Low, identity.High });
            var ended = false;
            for (var sequence = 1; sequence <= 4098; sequence++)
            {
                var request = ReparseWorkerFrames.Read(input);
                if (request.Session != first.Session || request.Sequence != sequence) throw ReparseWorkerFrames.Invalid();
                ReparseWorkerFrames.Shape(request.Payload);
                if (request.Command == "close")
                {
                    directory.Dispose(); directory = null;
                    anchor.Dispose();
                    ReparseWorkerFrames.Write(output, first.Session, sequence, "closed", new { });
                    return;
                }
                if (request.Command != "directory-next" || ended) throw ReparseWorkerFrames.Invalid();
                Verify();
                var entries = directory.ReadDirectoryPage(default);
                Verify(); ended = entries is null;
                ReparseWorkerFrames.Write(output, first.Session, sequence, "directory-page", new
                { Complete = ended, Entries = entries ?? Array.Empty<ReparseDirectoryEntry>() });
            }
            throw ReparseWorkerFrames.Invalid();
        }
        finally { directory?.Dispose(); }

        void Verify()
        {
            anchor.Verify(); directory!.Verify();
            if (!directory.ContainsDirectoryIdentity(anchor.Identity))
                throw new IOException("目录物理身份不在当前固定范围内。");
        }
    }
}
