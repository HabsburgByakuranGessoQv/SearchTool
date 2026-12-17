using System.Text.Json;
using SharedLeaseDraft;

namespace Search.Infrastructure.Discovery;

internal sealed record ReparseCompletedDirectory(string Scope, string Directory,
    ReparseFileIdentity Identity, ReparseDirectoryEntry[] Entries)
{
    internal ReparseFileIdentity? LinkIdentity { get; init; }
    internal ReparseFileIdentity? TargetIdentity { get; init; }
}

internal sealed record ReparseDirectoryIdentity(ReparseFileIdentity Directory,
    ReparseFileIdentity? Link, ReparseFileIdentity? Target);

internal static class ReparseDirectoryClient
{
    // Entire bounded directory is withheld until the worker's clean OS exit is confirmed.
    // Its entries remain discovery hints and must be pinned/revalidated before reading.
    internal static async Task<ReparseCompletedDirectory> ReadAsync(SharedReaderLease assets, string scope,
        string directory, TimeSpan timeout, CancellationToken token, Action chargePage, string? link = null, string relative = "",
        Action<ReparseDirectoryIdentity>? validateOpened = null)
    {
        ArgumentNullException.ThrowIfNull(chargePage);
        var first = new ReparseWorkerFrame { Version = 1, Session = new string('0', 32), Sequence = 0,
            Command = link is null ? "directory-open" : "linked-directory-open", Payload = link is null
                ? JsonSerializer.SerializeToElement(new { Scope = scope, Directory = directory })
                : JsonSerializer.SerializeToElement(new { Scope = scope, Link = link, Relative = relative }) };
        if (link is null) _ = ReparseDirectorySession.ValidateOpen(first);
        else if (ReparseLinkedDirectorySession.ValidateOpen(first).Alias != directory) throw ReparseWorkerFrames.Invalid();
        _ = ReparseWorkerFrames.Decode(JsonSerializer.SerializeToUtf8Bytes(first));
        var connection = await ReparseWorkerConnection.StartAsync(assets, timeout, token).ConfigureAwait(false);
        try
        {
            var opened = await Exchange(first with { Session = connection.Session }, "directory-opened").ConfigureAwait(false);
            if (link is null) ReparseWorkerFrames.Shape(opened, "Scope", "Directory", "Volume", "Low", "High");
            else ReparseWorkerFrames.Shape(opened, "Scope", "Directory", "Volume", "Low", "High",
                "LinkVolume", "LinkLow", "LinkHigh", "TargetVolume", "TargetLow", "TargetHigh");
            var identity = new ReparseFileIdentity(opened.GetProperty("Volume").GetUInt64(),
                opened.GetProperty("Low").GetUInt64(), opened.GetProperty("High").GetUInt64());
            if (!identity.Valid || opened.GetProperty("Scope").GetString() != scope ||
                opened.GetProperty("Directory").GetString() != directory) throw ReparseWorkerFrames.Invalid();
            ReparseFileIdentity? linkIdentity = null, targetIdentity = null;
            if (link is not null)
            {
                linkIdentity = ReadIdentity("Link"); targetIdentity = ReadIdentity("Target");
            }
            // Reject changed candidates and repeated physical directories before requesting any page.
            validateOpened?.Invoke(new(identity, linkIdentity, targetIdentity));
            var entries = new List<ReparseDirectoryEntry>(); var names = new HashSet<string>(StringComparer.Ordinal);
            var characters = 0; var sequence = 0; var complete = false;
            while (!complete)
            {
                if (++sequence > 4097) throw new IOException("目录候选分页超限，未发布不完整发现结果。");
                chargePage();
                var payload = await Exchange(Frame("directory-next", sequence), "directory-page").ConfigureAwait(false);
                ReparseWorkerFrames.Shape(payload, "Complete", "Entries");
                complete = payload.GetProperty("Complete").GetBoolean();
                var page = DecodeEntries(payload.GetProperty("Entries"));
                if (complete && page.Length != 0 || page.Length > 65536 - entries.Count) throw ReparseWorkerFrames.Invalid();
                foreach (var entry in page)
                {
                    if (!names.Add(entry.Name) || entry.Name.Length > 8 * 1024 * 1024 - characters)
                        throw new IOException("目录重复条目或名称预算超限，未发布候选流。");
                    characters += entry.Name.Length; entries.Add(entry);
                }
            }
            await connection.ExchangeAsync(async (stream, cancellation) =>
            {
                var reply = await ReparseWorkerClient.ExchangeFrame(stream, Frame("close", ++sequence), "closed", cancellation).ConfigureAwait(false);
                ReparseWorkerFrames.Shape(reply);
                if (await stream.ReadAsync(new byte[1], cancellation).ConfigureAwait(false) != 0) throw ReparseWorkerFrames.Invalid();
                return true;
            }).ConfigureAwait(false);
            await connection.ConfirmClosedAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(scope, directory, identity, entries.ToArray()) { LinkIdentity = linkIdentity, TargetIdentity = targetIdentity };

            ReparseFileIdentity ReadIdentity(string prefix)
            {
                var result = new ReparseFileIdentity(opened.GetProperty(prefix + "Volume").GetUInt64(),
                    opened.GetProperty(prefix + "Low").GetUInt64(), opened.GetProperty(prefix + "High").GetUInt64());
                if (!result.Valid || result.Volume != identity.Volume) throw ReparseWorkerFrames.Invalid();
                return result;
            }
        }
        catch (Exception failure)
        {
            try { await connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
        Task<JsonElement> Exchange(ReparseWorkerFrame frame, string state) => connection.ExchangeAsync(
            (stream, cancellation) => ReparseWorkerClient.ExchangeFrame(stream, frame, state, cancellation));
        ReparseWorkerFrame Frame(string command, int sequence) => new() { Version = 1, Session = connection.Session,
            Sequence = sequence, Command = command, Payload = JsonSerializer.SerializeToElement(new { }) };
    }

    internal static ReparseDirectoryEntry[] DecodeEntries(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 728) throw ReparseWorkerFrames.Invalid();
        var entries = new List<ReparseDirectoryEntry>();
        foreach (var item in value.EnumerateArray())
        {
            ReparseWorkerFrames.Shape(item, "Name", "FileIdLow", "FileIdHigh", "Size", "Attributes", "ReparseTag");
            var name = item.GetProperty("Name").GetString() ?? throw ReparseWorkerFrames.Invalid();
            if (name.Length is < 1 or > 255 || name.Contains('\\') || name.Contains('/')) throw ReparseWorkerFrames.Invalid();
            _ = ReparseSourceSpelling.Components(@"C:\scope\" + name);
            var low = item.GetProperty("FileIdLow").GetUInt64(); var high = item.GetProperty("FileIdHigh").GetUInt64();
            var size = item.GetProperty("Size").GetInt64();
            var attributes = (FileAttributes)item.GetProperty("Attributes").GetInt32();
            var tag = item.GetProperty("ReparseTag").GetUInt32();
            if ((low == 0 && high == 0) || size < 0 || !attributes.HasFlag(FileAttributes.ReparsePoint) && tag != 0)
                throw ReparseWorkerFrames.Invalid();
            entries.Add(new(name, low, high, size, attributes, tag));
        }
        return entries.ToArray();
    }
}
