using System.Buffers.Binary;
using System.Security.Cryptography;
using Search.Engine;

namespace Search.Application;

// One owned, delete-on-close encrypted snapshot. Callers must retain the original
// matching result until the snapshot has been sealed and every replay has completed.
internal sealed class LegacyEncryptedSnapshot : IDisposable
{
    internal const int MaximumCharacters = 128 * 1024 * 1024;
    private const int BlockCharacters = 8192;
    private const int TagLength = 16;
    private readonly Stream stream;
    private readonly byte[] key;
    private readonly byte[] prefix;
    private readonly AesGcm cipher;
    private readonly byte[] writePlain = new byte[BlockCharacters * 2];
    private readonly byte[] writeEncrypted = new byte[BlockCharacters * 2];
    private readonly byte[] writeTag = new byte[TagLength];
    private readonly byte[] writeHeader = new byte[4];
    private readonly byte[] writeNonce = new byte[12];
    private long blocks;
    private int characters;
    private bool failed, sealedForReading, readerActive, writerActive, resourcesReleased;
    private volatile bool disposed;
    private readonly object readerGate = new();
    private SnapshotReader? activeReader;

    internal LegacyEncryptedSnapshot() : this(LineEvidenceScratch.Open) { }

    internal LegacyEncryptedSnapshot(Func<Stream> openScratch)
    {
        ArgumentNullException.ThrowIfNull(openScratch);
        key = RandomNumberGenerator.GetBytes(32);
        try
        {
            prefix = RandomNumberGenerator.GetBytes(4);
            prefix.CopyTo(writeNonce, 0);
            cipher = new AesGcm(key, TagLength);
            try
            {
                stream = openScratch() ?? throw new IOException("无法创建正文快照。");
                try
                {
                    if (!stream.CanRead || !stream.CanWrite || !stream.CanSeek || stream.Length != 0)
                        throw new IOException("正文快照工作区无效。");
                }
                catch { stream.Dispose(); throw; }
            }
            catch { cipher.Dispose(); throw; }
        }
        catch { CryptographicOperations.ZeroMemory(key); throw; }
    }

    internal async Task AppendAsync(ReadOnlyMemory<char> text, CancellationToken token)
    {
        BeginWrite("正文快照不可写入。");
        try
        {
            if (text.Length > MaximumCharacters - characters) throw new IOException("文件过长，暂时无法完整统计。");
            while (!text.IsEmpty)
            {
                token.ThrowIfCancellationRequested(); ThrowIfClosed();
                var take = Math.Min(text.Length, BlockCharacters);
                var bytes = take * 2;
                try
                {
                    for (var index = 0; index < take; index++)
                        BinaryPrimitives.WriteUInt16LittleEndian(writePlain.AsSpan(index * 2), text.Span[index]);
                    BinaryPrimitives.WriteInt32LittleEndian(writeHeader, bytes);
                    BinaryPrimitives.WriteInt64LittleEndian(writeNonce.AsSpan(4), blocks);
                    cipher.Encrypt(writeNonce, writePlain.AsSpan(0, bytes), writeEncrypted.AsSpan(0, bytes), writeTag, writeHeader);
                    await stream.WriteAsync(writeHeader, token).ConfigureAwait(false); ThrowIfClosed();
                    await stream.WriteAsync(writeEncrypted.AsMemory(0, bytes), token).ConfigureAwait(false); ThrowIfClosed();
                    await stream.WriteAsync(writeTag, token).ConfigureAwait(false); ThrowIfClosed();
                    blocks = checked(blocks + 1); characters = checked(characters + take);
                    text = text[take..];
                }
                finally { CryptographicOperations.ZeroMemory(writePlain.AsSpan(0, bytes)); }
            }
            lock (readerGate) { ThrowIfClosed(); failed = false; }
        }
        finally { EndWrite(); }
    }

    internal async Task SealAsync(CancellationToken token)
    {
        BeginWrite("正文快照无法完成。");
        try
        {
            await stream.FlushAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (readerGate) { ThrowIfClosed(); sealedForReading = true; failed = false; }
        }
        finally { EndWrite(); }
    }

    private void BeginWrite(string message)
    {
        lock (readerGate)
        {
            if (disposed || failed || sealedForReading || writerActive) throw new InvalidOperationException(message);
            writerActive = true; failed = true;
        }
    }

    private void EndWrite()
    {
        lock (readerGate) writerActive = false;
        ReleaseResourcesIfReady();
    }

    private void ThrowIfClosed()
    {
        if (disposed) throw new ObjectDisposedException(nameof(LegacyEncryptedSnapshot));
    }

    internal TextReader OpenReader(LegacyTextByteLayout byteLayout = LegacyTextByteLayout.None)
    {
        lock (readerGate)
        {
            if (disposed || failed || !sealedForReading || readerActive || writerActive) throw new InvalidOperationException("正文快照不可读取。");
            stream.Position = 0;
            var reader = new SnapshotReader(this, byteLayout);
            readerActive = true;
            return activeReader = reader;
        }
    }

    public void Dispose()
    {
        SnapshotReader? reader;
        lock (readerGate)
        {
            if (disposed) return;
            disposed = true;
            reader = activeReader;
        }
        try { reader?.Dispose(); }
        finally { ReleaseResourcesIfReady(); }
    }

    private void ReleaseResourcesIfReady()
    {
        lock (readerGate)
        {
            if (!disposed || readerActive || writerActive || resourcesReleased) return;
            resourcesReleased = true;
        }
        try { stream.Dispose(); }
        finally
        {
            try { cipher.Dispose(); }
            finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(writePlain); }
        }
    }

    private sealed class SnapshotReader(LegacyEncryptedSnapshot owner, LegacyTextByteLayout byteLayout) : TextReader, ILegacyTextByteLayoutReader
    {
        private readonly char[] block = new char[BlockCharacters];
        private readonly byte[] header = new byte[4];
        private readonly byte[] encrypted = new byte[BlockCharacters * 2];
        private readonly byte[] plain = new byte[BlockCharacters * 2];
        private readonly byte[] tag = new byte[TagLength];
        private readonly byte[] nonce = CreateNonce(owner.prefix);
        private int blockLength;
        private int offset;
        private int progressCharacters;
        private long nextBlock;
        private int reading;
        private volatile bool closed;
        public LegacyTextByteLayout LegacyByteLayout => byteLayout;

        public override async ValueTask<int> ReadAsync(Memory<char> destination, CancellationToken token = default)
        {
            if (closed || owner.disposed) throw new ObjectDisposedException(nameof(SnapshotReader));
            token.ThrowIfCancellationRequested();
            if (destination.IsEmpty) return 0;
            if (Interlocked.Exchange(ref reading, 1) != 0) throw new InvalidOperationException("正文快照正在读取，不能同时读取同一位置。");
            try
            {
                if (closed || owner.disposed) throw new ObjectDisposedException(nameof(SnapshotReader));
                if (offset == blockLength)
                {
                    Array.Clear(block, 0, blockLength); blockLength = 0; offset = 0;
                    if (nextBlock == owner.blocks)
                    {
                        if (owner.stream.Position != owner.stream.Length) throw new IOException("正文快照长度无法确认。");
                        if (progressCharacters > 0) { progressCharacters = 0; LegacyReplayProgress.Report(); }
                        return 0;
                    }
                    try
                    {
                        await owner.stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
                        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
                        if (length is < 2 or > BlockCharacters * 2 || (length & 1) != 0) throw new IOException("正文快照格式无效。");
                        try
                        {
                            await owner.stream.ReadExactlyAsync(encrypted.AsMemory(0, length), token).ConfigureAwait(false);
                            await owner.stream.ReadExactlyAsync(tag, token).ConfigureAwait(false);
                            BinaryPrimitives.WriteInt64LittleEndian(nonce.AsSpan(4), nextBlock);
                            owner.cipher.Decrypt(nonce, encrypted.AsSpan(0, length), tag, plain.AsSpan(0, length), header);
                            blockLength = length / 2;
                            for (var index = 0; index < blockLength; index++)
                                block[index] = (char)BinaryPrimitives.ReadUInt16LittleEndian(plain.AsSpan(index * 2));
                            nextBlock++;
                        }
                        finally { CryptographicOperations.ZeroMemory(plain.AsSpan(0, length)); }
                    }
                    catch (CryptographicException error) { Dispose(); throw new IOException("正文快照无法确认，请重新检查。", error); }
                    catch { Dispose(); throw; }
                }
                if (closed || owner.disposed) throw new ObjectDisposedException(nameof(SnapshotReader));
                var take = Math.Min(destination.Length, blockLength - offset);
                block.AsMemory(offset, take).CopyTo(destination); offset += take;
                progressCharacters += take;
                if (progressCharacters >= 65536) { progressCharacters = 0; LegacyReplayProgress.Report(); }
                return take;
            }
            finally
            {
                lock (owner.readerGate)
                {
                    Volatile.Write(ref reading, 0);
                    if (closed) ClearAndRelease();
                }
                owner.ReleaseResourcesIfReady();
            }
        }

        public override Task<int> ReadAsync(char[] buffer, int index, int count) => ReadAsync(buffer.AsMemory(index, count)).AsTask();
        private static byte[] CreateNonce(byte[] prefix)
        {
            var value = new byte[12]; prefix.CopyTo(value, 0); return value;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (owner.readerGate)
                {
                    if (!closed)
                    {
                        closed = true;
                        if (Volatile.Read(ref reading) == 0) ClearAndRelease();
                    }
                }
                owner.ReleaseResourcesIfReady();
            }
            base.Dispose(disposing);
        }

        // The gate is held; never release the stream to another reader while a read is in flight.
        private void ClearAndRelease()
        {
            Array.Clear(block); CryptographicOperations.ZeroMemory(plain);
            if (ReferenceEquals(owner.activeReader, this))
            { owner.readerActive = false; owner.activeReader = null; }
        }
    }
}
