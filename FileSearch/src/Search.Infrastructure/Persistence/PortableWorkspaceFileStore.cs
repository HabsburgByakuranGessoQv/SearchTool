using Search.Contracts;

namespace Search.Infrastructure.Persistence;

// A publication succeeded, but closing its handle reported an error. Callers
// must reconcile this exact ID instead of repeating an import as a new item.
public sealed class PortableWorkspacePublishedException(PortableWorkspaceImportReceipt receipt, Exception inner)
    : IOException("会话已经保存，但关闭文件时未能确认状态；请按保存标识重新读取，不要重复导入。", inner)
{
    public PortableWorkspaceImportReceipt Receipt { get; } = receipt;
}

public sealed class PortableWorkspaceFileStore(string dataDirectory)
{
    internal Func<string>? NewId { get; set; }
    internal Func<string, Task>? BeforePublish { get; set; }

    public Task<PortableWorkspaceImportReceipt> ImportAsync(Stream source, CancellationToken cancellationToken = default) =>
        ImportAsync(NewId?.Invoke() ?? Guid.NewGuid().ToString("N"), source, cancellationToken);

    // A remote caller can choose a fresh ID before uploading, then reconcile
    // that exact ID if its completion reply is lost. Replays never replace it.
    public Task<PortableWorkspaceImportReceipt> ImportAsync(string operationId, Stream source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return StoreAsync(operationId, async (output, token) =>
        {
            using var tee = new RecordingInput(source, output);
            using var stage = await PortableWorkspaceStaging.ReadAsync(tee, token).ConfigureAwait(false);
            return (stage.Receipt, stage.Summaries(token));
        }, cancellationToken);
    }

    public Task<PortableWorkspaceImportReceipt> SaveAsync(string operationId, PortableWorkspaceExportSnapshot snapshot,
        CancellationToken cancellationToken = default, Action<long>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return StoreAsync(operationId, async (output, token) =>
        {
            var integrity = await snapshot.WriteAsync(output, token, progress).ConfigureAwait(false);
            return (integrity, snapshot.Summaries(token));
        }, cancellationToken);
    }

    private async Task<PortableWorkspaceImportReceipt> StoreAsync(string operationId,
        Func<Stream, CancellationToken, Task<(PortableWorkspaceReceipt Integrity, PortableSessionSummary[] Sessions)>> write,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var directory = new PortableWorkspaceDirectory(dataDirectory, create: true);
        PortableWorkspaceDirectory.ValidateId(operationId);
        var id = operationId;
        if (directory.ListIds().Length >= PortableWorkspaceDirectory.MaximumPackages) throw new IOException("已保存会话达到 512 个，请先另存整理。");
        using var file = directory.Create(id);
        PortableWorkspaceImportReceipt? published = null;
        try
        {
            var (integrity, sessions) = await write(file.Stream, cancellationToken).ConfigureAwait(false);
            if (integrity.Bytes != file.Stream.Length) throw new InvalidDataException("会话保存长度无法确认。");
            await file.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            file.Stream.Flush(flushToDisk: true);
            var receipt = new PortableWorkspaceImportReceipt(id, integrity, sessions);
            PortableWorkspaceProtocol.ValidateReceipt(receipt, id);
            if (BeforePublish is { } before) await before(id).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            using (directory.LockPublication())
            {
                if (directory.ListIds().Length >= PortableWorkspaceDirectory.MaximumPackages) throw new IOException("已保存会话达到 512 个，请先另存整理。");
                cancellationToken.ThrowIfCancellationRequested();
                file.Publish(directory.Root, id);
                // Cancellation after this atomic commit must not be reported as
                // an uncommitted import. The receipt identifies the saved item.
                published = receipt;
            }
            file.Dispose();
            return published;
        }
        catch (Exception error)
        {
            if (published is not null) throw new PortableWorkspacePublishedException(published, error);
            try { file.Discard(); file.Dispose(); }
            catch (Exception cleanup)
            {
                error.Data["PortableWorkspace.FileCleanup"] = cleanup;
                throw new IOException("会话未发布；未能确认临时文件已清理，已有会话和原文件保持不变。", error);
            }
            throw;
        }
    }

    public async Task<PortableWorkspaceImportReceipt> ReadReceiptAsync(string id, CancellationToken cancellationToken = default,
        Action<long>? progress = null)
    {
        using var stage = await OpenAsync(id, cancellationToken: cancellationToken, progress: progress).ConfigureAwait(false);
        return new(id, stage.Receipt, stage.Summaries(cancellationToken));
    }

    public PortableWorkspaceEntry[] List(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var directory = new PortableWorkspaceDirectory(dataDirectory, create: true);
        var entries = new List<PortableWorkspaceEntry>();
        foreach (var id in directory.ListIds())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var input = directory.OpenRead(id);
                entries.Add(new(id, PortableWorkspaceDirectory.Stamp(input.SafeFileHandle), null));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { entries.Add(new(id, null, "保存文件暂不可读取或已变化。")); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return entries.ToArray();
    }

    public async Task<PortableWorkspaceStaging> OpenAsync(string id, PortableWorkspaceFileStamp? expected = null,
        CancellationToken cancellationToken = default, Action<long>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var directory = new PortableWorkspaceDirectory(dataDirectory, create: false);
        using var input = directory.OpenRead(id, expected);
        // Every open validates the complete saved package again, including
        // semantic dependencies. An old catalog stamp is not content proof.
        using var observed = new RecordingInput(input, null, progress);
        var stage = await PortableWorkspaceStaging.ReadAsync(observed, cancellationToken).ConfigureAwait(false);
        try { input.Dispose(); return stage; }
        catch (Exception error)
        {
            try { stage.Dispose(); }
            catch (Exception cleanup) { error.Data["PortableWorkspace.StageCleanup"] = cleanup; }
            throw;
        }
    }

    // The destination must belong to the caller's atomic save operation. This
    // method never publishes or replaces an arbitrary destination path.
    public async Task<PortableWorkspaceReceipt> CopyVerifiedAsync(string id, Stream destination,
        PortableWorkspaceFileStamp? expected = null, CancellationToken cancellationToken = default, Action<long>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("输出流不可写。", nameof(destination));
        cancellationToken.ThrowIfCancellationRequested();
        using var directory = new PortableWorkspaceDirectory(dataDirectory, create: false);
        using var input = directory.OpenRead(id, expected);
        PortableWorkspaceReceipt receipt;
        using (var observed = new RecordingInput(input, null, progress))
        using (var stage = await PortableWorkspaceStaging.ReadAsync(observed, cancellationToken).ConfigureAwait(false))
            receipt = stage.Receipt;
        input.Position = 0;
        await input.CopyToAsync(destination, 65536, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return receipt;
    }

    private sealed class RecordingInput(Stream source, Stream? destination, Action<long>? progress = null) : Stream
    {
        private long bytes;
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var read = await source.ReadAsync(buffer, token).ConfigureAwait(false);
            if (bytes > PortableWorkspaceContract.MaximumBytes - read) throw new InvalidDataException("会话文件超过容量。");
            if (read != 0 && destination is not null) await destination.WriteAsync(buffer[..read], token).ConfigureAwait(false);
            bytes += read;
            if (read != 0) progress?.Invoke(bytes);
            return read;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        // Source and destination are owned by the caller, never by this tee.
    }
}

