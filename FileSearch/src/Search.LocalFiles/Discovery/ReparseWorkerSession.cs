using System.Security.Cryptography;
using System.Text.Json;

namespace Search.Infrastructure.Discovery;

/// <summary>Child-side only. Must not run in Host: native calls require an externally killable process.</summary>
internal static class ReparseWorkerSession
{
    // Child entry only. Product search routes remain disabled until parent supervision is complete.
    internal static void Run(Stream input, Stream output, string expectedSession)
    {
        ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(output);
        if (!input.CanRead || !output.CanWrite) throw new ArgumentException("工作进程管道不可用。");
        ReparseReadLease? lease = null;
        try
        {
            var first = ReparseWorkerFrames.Read(input);
            if (first.Session != expectedSession) throw ReparseWorkerFrames.Invalid();
            if (first.Command == "linked-directory-open")
            {
                ReparseLinkedDirectorySession.Run(first, input, output); return;
            }
            if (first.Command == "directory-open")
            {
                ReparseDirectorySession.Run(first, input, output);
                return;
            }
            ValidateOpen(first);
            var value = first.Payload;
            var scope = value.GetProperty("Scope").GetString()!;
            var link = value.GetProperty("Link").GetString()!;
            var relative = value.GetProperty("Relative").GetString()!;
            var budget = new ReparseReadBudget(value.GetProperty("MaximumBytes").GetInt64(), value.GetProperty("MaximumReads").GetInt32());
            var saved = DecodeSaved(value.GetProperty("SavedSource"));
            lease = saved is null ? ReparseReadLease.Capture(scope, link, relative, budget, default) :
                ReparseReadLease.Reopen(saved, scope, budget, default);
            var metadata = lease.CaptureMetadata();
            ReparseWorkerFrames.Write(output, first.Session, 0, "opened", new
            { Source = Convert.ToBase64String(ReparseStoredSourceCodec.Encode(lease.Source)), Length = lease.Source.Evidence.Origin.Length,
                Metadata = metadata });
            for (var sequence = 1; sequence <= 1048576; sequence++)
            {
                var request = ReparseWorkerFrames.Read(input);
                if (request.Session != first.Session || request.Sequence != sequence) throw ReparseWorkerFrames.Invalid();
                if (request.Command == "close")
                {
                    ReparseWorkerFrames.Shape(request.Payload);
                    if (lease.CaptureMetadata() != metadata) throw new IOException("链接元数据在读取时变化，未确认完整结果。");
                    lease.Dispose(); lease = null;
                    // An acknowledgement means lease cleanup finished, not that the OS process exited.
                    ReparseWorkerFrames.Write(output, first.Session, sequence, "closed", new { });
                    return;
                }
                if (request.Command != "read") throw ReparseWorkerFrames.Invalid();
                ReparseWorkerFrames.Shape(request.Payload, "Offset", "Count");
                var offset = request.Payload.GetProperty("Offset").GetInt64();
                var count = request.Payload.GetProperty("Count").GetInt32();
                var bytes = lease.Read(offset, count, default);
                try { ReparseWorkerFrames.Write(output, first.Session, sequence, "data", new { Offset = offset, Bytes = bytes }); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            throw ReparseWorkerFrames.Invalid();
        }
        finally { lease?.Dispose(); }
    }

    internal static void ValidateOpen(ReparseWorkerFrame frame)
    {
        if (frame.Command != "open" || frame.Sequence != 0) throw ReparseWorkerFrames.Invalid();
        var value = frame.Payload;
        ReparseWorkerFrames.Shape(value, "Scope", "Link", "Relative", "MaximumBytes", "MaximumReads", "SavedSource");
        var scope = value.GetProperty("Scope").GetString() ?? throw ReparseWorkerFrames.Invalid();
        var link = value.GetProperty("Link").GetString() ?? throw ReparseWorkerFrames.Invalid();
        var relative = value.GetProperty("Relative").GetString() ?? throw ReparseWorkerFrames.Invalid();
        _ = ReparseSourceSpelling.Components(scope, allowRoot: true); _ = ReparseSourceSpelling.Components(link);
        _ = ReparseTargetScope.AuthorizedDirectory.DescendantPath(scope, relative);
        if (!ReparseSourceSpelling.IsDescendant(scope, link)) throw ReparseWorkerFrames.Invalid();
        _ = new ReparseReadBudget(value.GetProperty("MaximumBytes").GetInt64(), value.GetProperty("MaximumReads").GetInt32());
        var saved = DecodeSaved(value.GetProperty("SavedSource"));
        if (saved is not null)
        {
            ReparseStoredSourceCodec.ValidateCurrentScope(saved, scope);
            if (saved.LinkPath != link || saved.Evidence.Origin.RelativePath != relative) throw ReparseWorkerFrames.Invalid();
        }
    }

    private static ReparseStoredSource? DecodeSaved(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        var text = value.GetString();
        if (text is not { Length: > 0 and <= 349528 }) throw ReparseWorkerFrames.Invalid();
        var bytes = Convert.FromBase64String(text);
        if (Convert.ToBase64String(bytes) != text) throw ReparseWorkerFrames.Invalid();
        return ReparseStoredSourceCodec.Decode(bytes);
    }
}
