using System.Runtime.CompilerServices;
using System.Text;
using Search.Contracts;
using Search.Engine;

namespace Search.Application;

internal readonly record struct LegacyBodyLine(long Number, long Offset, string Text, long? ByteOffset = null,
    bool HasCrLfTerminator = false, LegacyEncryptedSnapshot? Snapshot = null, int SnapshotLength = 0,
    ReadOnlyMemory<char>? ImmutableLine = null, bool ReopenRange = false, bool HasTerminator = false);

internal static class LegacyPerLineReader
{
    // Consumers must retain results as provisional until the complete source is verified.
    internal static async IAsyncEnumerable<LegacyBodyLine> ReadAsync(TextReader reader, TextLineBreaks breaks,
        int maximumLineCharacters, int bufferCharacters = 8192,
        [EnumeratorCancellation] CancellationToken token = default, ContentLineRange? range = null,
        Func<LegacyEncryptedSnapshot>? openOverflowSnapshot = null,
        int maximumSnapshotCharacters = LegacyEncryptedSnapshot.MaximumCharacters)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (maximumLineCharacters < 1) throw new ArgumentOutOfRangeException(nameof(maximumLineCharacters));
        if (maximumSnapshotCharacters is < 1 or > LegacyEncryptedSnapshot.MaximumCharacters)
            throw new ArgumentOutOfRangeException(nameof(maximumSnapshotCharacters));
        var memoryLimit = Math.Min(maximumLineCharacters, maximumSnapshotCharacters);
        if (bufferCharacters is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(bufferCharacters));
        if (range?.IsValid() == false) throw new ArgumentException("正文行范围无效。", nameof(range));
        var buffer = new char[bufferCharacters];
        var replay = reader is ILegacySharedReplayReader { IsAtStart: true } shared ? shared.SharedSource : null;
        var immutable = replay?.GetImmutableContent();
        var line = new StringBuilder(immutable is null ? Math.Min(memoryLimit, bufferCharacters) : 0);
        long position = 0, start = 0, number = 1;
        var layout = (reader as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;
        if (layout is not (LegacyTextByteLayout.None or LegacyTextByteLayout.Utf8WithMark or LegacyTextByteLayout.Utf16WithMark))
            throw new InvalidDataException("正文的原始字节位置无法确认。");
        long bytePosition = 0, byteStart = 0;
        var pendingCr = false;
        LegacyEncryptedSnapshot? snapshot = null;
        char[]? spillBuffer = null;
        var spillUsed = 0;
        var lineLength = 0;
        var immutableLine = immutable is not null; var reopenLine = false;

        void Advance(char value)
        {
            position = checked(position + 1);
            if (layout == LegacyTextByteLayout.Utf16WithMark) bytePosition = checked(bytePosition + 2);
            else if (layout == LegacyTextByteLayout.Utf8WithMark)
            {
                var width = value < '\u0080' ? 1 : value < '\u0800' ? 2 :
                    char.IsHighSurrogate(value) ? 4 : char.IsLowSurrogate(value) ? 0 : 3;
                bytePosition = checked(bytePosition + width);
            }
        }

        async ValueTask<LegacyBodyLine> CurrentAsync(bool hasCrLf = false, bool hasTerminator = false)
        {
            if (snapshot is not null)
            {
                try
                {
                    if (spillUsed > 0) await snapshot.AppendAsync(spillBuffer!.AsMemory(0, spillUsed), token).ConfigureAwait(false);
                    spillUsed = 0;
                    await snapshot.SealAsync(token).ConfigureAwait(false);
                }
                catch (Exception error) when (CanReplayAfterSnapshotFailure(error)) { SwitchToReplay(); }
            }
            ReadOnlyMemory<char>? slice = null;
            if (immutableLine)
            {
                if (immutable is null || start < 0 || start > immutable.Length || lineLength > immutable.Length - start)
                    throw new InvalidDataException("逐行正文范围无法确认。");
                slice = immutable.AsMemory((int)start, lineLength);
            }
            return new(number, start, line.ToString(), layout == LegacyTextByteLayout.None ? null : byteStart,
                layout != LegacyTextByteLayout.None && hasCrLf, snapshot, snapshot is null && !reopenLine ? 0 : lineLength, slice, reopenLine,
                hasTerminator);
        }
        void DisposeSnapshot()
        {
            var current = snapshot; snapshot = null;
            if (spillBuffer is not null) Array.Clear(spillBuffer);
            if (current is null) return;
            try { current.Dispose(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
            { if (!LegacySnapshotCleanup.Report()) throw new LegacySnapshotCleanupException(error); }
        }
        bool CanReplayAfterSnapshotFailure(Exception error) => replay?.HasIndependentReplay == true &&
            !LegacySnapshotCleanup.HasUnconfirmedCleanup(error) && error is (IOException or UnauthorizedAccessException or
                System.Security.SecurityException or System.Security.Cryptography.CryptographicException);
        void SwitchToReplay()
        {
            token.ThrowIfCancellationRequested();
            DisposeSnapshot();
            line.Clear(); spillUsed = 0; reopenLine = true;
        }
        void SwitchAtSnapshotLimit()
        {
            if (replay?.HasIndependentReplay != true) throw new IOException("正文行过长，本次无法确认逐行计数。");
            SwitchToReplay();
        }
        void StartNext()
        {
            DisposeSnapshot(); line.Clear(); spillUsed = 0; lineLength = 0; immutableLine = immutable is not null; reopenLine = false;
            number = checked(number + 1); start = position; byteStart = bytePosition;
        }

        bool InRange() => range is null || number >= range.First && (range.Last is not { } last || number <= last);
        ValueTask AppendAsync(char value)
        {
            if (!InRange()) return ValueTask.CompletedTask;
            if (immutableLine || reopenLine)
            { lineLength = checked(lineLength + 1); return ValueTask.CompletedTask; }
            if (snapshot is null && line.Length < memoryLimit)
            { line.Append(value); lineLength++; return ValueTask.CompletedTask; }
            if (snapshot is not null && spillUsed < spillBuffer!.Length - 1)
            {
                if (lineLength == maximumSnapshotCharacters)
                { SwitchAtSnapshotLimit(); lineLength = checked(lineLength + 1); return ValueTask.CompletedTask; }
                spillBuffer[spillUsed++] = value; lineLength++; return ValueTask.CompletedTask;
            }
            return AppendOverflowAsync(value);
        }
        async ValueTask AppendOverflowAsync(char value)
        {
            if (snapshot is null)
            {
                if (openOverflowSnapshot is null && replay?.HasIndependentReplay == true)
                {
                    reopenLine = true; line.Clear(); lineLength = checked(lineLength + 1); return;
                }
                if (openOverflowSnapshot is null) throw new InvalidDataException("正文行过长，本次无法确认逐行计数。");
                try
                {
                    snapshot = openOverflowSnapshot() ?? throw new IOException("无法创建逐行正文快照。");
                    spillBuffer = new char[8192];
                    await snapshot.AppendAsync(line.ToString().AsMemory(), token).ConfigureAwait(false);
                    line.Clear();
                }
                catch (Exception error) when (CanReplayAfterSnapshotFailure(error) ||
                    replay?.HasIndependentReplay == true && snapshot is null && error is ArgumentException &&
                    !LegacySnapshotCleanup.HasUnconfirmedCleanup(error))
                {
                    SwitchToReplay(); lineLength = checked(lineLength + 1); return;
                }
            }
            if (lineLength == maximumSnapshotCharacters)
            { SwitchAtSnapshotLimit(); lineLength = checked(lineLength + 1); return; }
            spillBuffer![spillUsed++] = value; lineLength++;
            if (spillUsed == spillBuffer.Length)
            {
                try { await snapshot.AppendAsync(spillBuffer.AsMemory(0, spillUsed), token).ConfigureAwait(false); spillUsed = 0; }
                catch (Exception error) when (CanReplayAfterSnapshotFailure(error)) { SwitchToReplay(); }
            }
        }

        try
        {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (read < 0 || read > buffer.Length) throw new InvalidDataException("正文读取结果无效。");
            if (read == 0) break;
            var nextCancellationCheck = 0;
            for (var index = 0; index < read; index++)
            {
                if (index >= nextCancellationCheck)
                {
                    token.ThrowIfCancellationRequested();
                    nextCancellationCheck = Math.Min(read, index + 1024);
                }
                var value = buffer[index];
                if (pendingCr)
                {
                    pendingCr = false;
                    if (value == '\n')
                    {
                        Advance(value);
                        if (InRange()) yield return await CurrentAsync(hasCrLf: true, hasTerminator: true).ConfigureAwait(false);
                        StartNext();
                        continue;
                    }
                    if (!breaks.IgnoreCarriageReturn)
                    {
                        if (InRange()) yield return await CurrentAsync(hasTerminator: true).ConfigureAwait(false);
                        StartNext();
                    }
                    else await AppendAsync('\r').ConfigureAwait(false);
                }
                if (value is not ('\r' or '\n'))
                {
                    var length = nextCancellationCheck - index;
                    var separator = buffer.AsSpan(index, length).IndexOfAny('\r', '\n');
                    if (separator >= 0) length = separator;
                    var include = InRange();
                    if (include && (immutableLine || reopenLine)) length = Math.Min(length, int.MaxValue - lineLength);
                    else if (include) length = snapshot is null
                        ? Math.Min(length, memoryLimit - line.Length)
                        : Math.Min(length, Math.Min(spillBuffer!.Length - spillUsed, maximumSnapshotCharacters - lineLength));
                    if (length > 0)
                    {
                        if (include)
                        {
                            if (!immutableLine && !reopenLine)
                            {
                                if (snapshot is null) line.Append(buffer, index, length);
                                else { Array.Copy(buffer, index, spillBuffer!, spillUsed, length); spillUsed += length; }
                            }
                            lineLength += length;
                        }
                        if (layout == LegacyTextByteLayout.None) position = checked(position + length);
                        else if (layout == LegacyTextByteLayout.Utf16WithMark)
                        {
                            position = checked(position + length);
                            bytePosition = checked(bytePosition + 2L * length);
                        }
                        else
                        {
                            // Keep the original UTF-16-unit accounting, including a
                            // surrogate pair split across reads, while updating the
                            // absolute counters once per bounded block.
                            long byteLength = 0;
                            for (var i = 0; i < length; i++)
                            {
                                var character = buffer[index + i];
                                byteLength += character < '\u0080' ? 1 : character < '\u0800' ? 2 :
                                    char.IsHighSurrogate(character) ? 4 : char.IsLowSurrogate(character) ? 0 : 3;
                            }
                            position = checked(position + length);
                            bytePosition = checked(bytePosition + byteLength);
                        }
                        if (snapshot is not null && spillUsed == spillBuffer!.Length)
                        {
                            try { await snapshot.AppendAsync(spillBuffer.AsMemory(0, spillUsed), token).ConfigureAwait(false); spillUsed = 0; }
                            catch (Exception error) when (CanReplayAfterSnapshotFailure(error)) { SwitchToReplay(); }
                        }
                        index += length - 1;
                        continue;
                    }
                }
                Advance(value);
                if (value == '\r') pendingCr = true;
                else if (value == '\n' && !breaks.IgnoreLineFeed)
                {
                    if (InRange()) yield return await CurrentAsync(hasTerminator: true).ConfigureAwait(false);
                    StartNext();
                }
                else await AppendAsync(value).ConfigureAwait(false);
            }
        }
        token.ThrowIfCancellationRequested();
        if (pendingCr)
        {
            if (breaks.IgnoreCarriageReturn) await AppendAsync('\r').ConfigureAwait(false);
            else
            {
                if (InRange()) yield return await CurrentAsync(hasTerminator: true).ConfigureAwait(false);
                line.Clear(); start = position; byteStart = bytePosition;
            }
        }
        if (position > start && InRange())
        {
            token.ThrowIfCancellationRequested();
            yield return await CurrentAsync().ConfigureAwait(false);
        }
        }
        finally
        {
            Array.Clear(buffer);
            line.Clear();
            DisposeSnapshot();
        }
    }
}
