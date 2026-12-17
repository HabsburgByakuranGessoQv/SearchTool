using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using SharedLeaseDraft;

namespace Search.Infrastructure.Discovery;

/// <summary>Strict private client, not a public search capability. Completion requires clean OS exit.</summary>
internal sealed class ReparseWorkerClient : IAsyncDisposable
{
    private readonly ReparseWorkerConnection connection;
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly ReparseStoredSource observed;
    private readonly Search.Application.LinkedContentMetadata metadata;
    private int sequence;
    private bool closed;
    internal long Length => observed.Evidence.Origin.Length;

    private ReparseWorkerClient(ReparseWorkerConnection connection, ReparseStoredSource observed, Search.Application.LinkedContentMetadata metadata)
    { this.connection = connection; this.observed = observed; this.metadata = metadata; }

    internal static async Task<ReparseWorkerClient> OpenAsync(SharedReaderLease trustedAssets, string currentScope,
        string link, string relative, long maximumBytes, int maximumReads, ReparseStoredSource? saved,
        TimeSpan timeout, CancellationToken token)
    {
        var payload = JsonSerializer.SerializeToElement(new { Scope = currentScope, Link = link, Relative = relative,
            MaximumBytes = maximumBytes, MaximumReads = maximumReads,
            SavedSource = saved is null ? null : Convert.ToBase64String(ReparseStoredSourceCodec.Encode(saved)) });
        var prototype = new ReparseWorkerFrame { Version = 1, Session = new string('0', 32), Sequence = 0, Command = "open", Payload = payload };
        ReparseWorkerSession.ValidateOpen(prototype);
        var preflight = Encode(prototype); // Reject the full frame budget before asset acquisition or launch.
        CryptographicOperations.ZeroMemory(preflight);
        var connection = await ReparseWorkerConnection.StartAsync(trustedAssets, timeout, token).ConfigureAwait(false);
        try
        {
            var frame = prototype with { Session = connection.Session };
            var source = await connection.ExchangeAsync(async (stream, cancellation) =>
            {
                var response = await ExchangeFrame(stream, frame, "opened", cancellation).ConfigureAwait(false);
                var opened = ReparseWorkerReplies.Opened(response, currentScope, link, relative, saved);
                return (Source: opened, Metadata: ReparseWorkerReplies.Metadata(response, opened.Evidence.Origin.Length));
            }).ConfigureAwait(false);
            return new(connection, source.Source, source.Metadata);
        }
        catch (Exception failure)
        {
            try { await connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
    }

    internal async Task<byte[]> ReadAsync(long offset, int count, CancellationToken token)
    {
        if (offset < 0 || offset > Length || count is < 1 or > 65536) throw new ArgumentOutOfRangeException();
        await serial.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (closed || sequence >= 1048575) throw new IOException("链接读取会话已结束或需先关闭。");
            var frame = Frame("read", JsonSerializer.SerializeToElement(new { Offset = offset, Count = count }));
            return await connection.ExchangeAsync(async (stream, deadline) =>
            {
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline, token);
                var payload = await ExchangeFrame(stream, frame, "data", cancellation.Token).ConfigureAwait(false);
                var bytes = ReparseWorkerReplies.Data(payload, offset, count, Length);
                try { cancellation.Token.ThrowIfCancellationRequested(); return bytes; }
                catch { CryptographicOperations.ZeroMemory(bytes); throw; }
            }).ConfigureAwait(false);
        }
        finally { serial.Release(); }
    }

    internal async Task<ReparseStoredSource> CompleteAsync(CancellationToken token)
    {
        await serial.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (closed) throw new IOException("链接读取会话已经结束。");
            closed = true;
            var frame = Frame("close", JsonSerializer.SerializeToElement(new { }));
            await connection.ExchangeAsync(async (stream, deadline) =>
            {
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline, token);
                var payload = await ExchangeFrame(stream, frame, "closed", cancellation.Token).ConfigureAwait(false);
                ReparseWorkerFrames.Shape(payload);
                // No extra frames or trailing bytes may be hidden behind the close acknowledgement.
                var extra = new byte[1];
                if (await stream.ReadAsync(extra, cancellation.Token).ConfigureAwait(false) != 0) throw ReparseWorkerFrames.Invalid();
                return true;
            }).ConfigureAwait(false);
            await connection.ConfirmClosedAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return observed;
        }
        catch (Exception failure)
        {
            try { await connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
        finally { serial.Release(); }
    }

    internal async Task<Search.Contracts.LinkedFileSource> CompleteSourceAsync(CancellationToken token) =>
        ReparsePublicSource.FromCompleted(await CompleteAsync(token).ConfigureAwait(false));

    internal async Task<ReparseCompletedRead> ReadCompletedAsync(int maximumBytes, CancellationToken token)
    {
        if (maximumBytes is < 0 or > ReparseCompletedRead.MaximumBytes) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        byte[]? bytes = null;
        try
        {
            if (Length > maximumBytes)
                throw new IOException("链接文件超过本次有界完整读取上限；未截断或作为无命中。");
            bytes = new byte[checked((int)Length)];
            for (var offset = 0; offset < bytes.Length;)
            {
                token.ThrowIfCancellationRequested();
                var chunk = await ReadAsync(offset, Math.Min(65536, bytes.Length - offset), token).ConfigureAwait(false);
                try
                {
                    if (chunk.Length == 0) throw new EndOfStreamException("链接读取未达到冻结长度。");
                    chunk.CopyTo(bytes, offset); offset += chunk.Length;
                }
                finally { CryptographicOperations.ZeroMemory(chunk); }
            }
            // No caller can observe the bytes before the child releases its pinned handles,
            // the private pipe reaches EOF and the supervisor confirms a successful OS exit.
            var source = await CompleteSourceAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var completed = ReparseCompletedRead.Take(bytes, source, metadata);
            bytes = null;
            return completed;
        }
        catch (Exception failure)
        {
            try { await DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
        finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    }

    private ReparseWorkerFrame Frame(string command, JsonElement payload) => new()
    { Version = 1, Session = connection.Session, Sequence = checked(++sequence), Command = command, Payload = payload };

    private static byte[] Encode(ReparseWorkerFrame frame)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        if (bytes.Length > ReparseWorkerFrames.MaximumBytes) throw ReparseWorkerFrames.Invalid();
        _ = ReparseWorkerFrames.Decode(bytes); return bytes;
    }

    internal static async Task<JsonElement> ExchangeFrame(Stream stream, ReparseWorkerFrame frame, string state, CancellationToken token)
    {
        var request = Encode(frame);
        try
        {
            var prefix = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(prefix, request.Length);
            await stream.WriteAsync(prefix, token).ConfigureAwait(false);
            await stream.WriteAsync(request, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
            await stream.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
            if (length is < 2 or > ReparseWorkerFrames.MaximumBytes) throw ReparseWorkerFrames.Invalid();
            var response = new byte[length];
            try
            {
                await stream.ReadExactlyAsync(response, token).ConfigureAwait(false);
                return ReparseWorkerReplies.Payload(response, frame.Session, frame.Sequence, state);
            }
            finally { CryptographicOperations.ZeroMemory(response); }
        }
        finally { CryptographicOperations.ZeroMemory(request); }
    }

    public async ValueTask DisposeAsync()
    {
        // Connection cancellation breaks any in-flight pipe operation; do not wait for the UI's serial lock.
        await connection.DisposeAsync().ConfigureAwait(false);
    }
}
