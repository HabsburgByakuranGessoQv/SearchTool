using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Text.Json;
using System.Threading.Channels;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    // The receiver must discard all bytes on failure and apply reset records before publication.
    internal async Task<ArchiveTransferReceipt> CopyHistoricalEvidenceAsync(HitNavigationRequest request, Stream destination,
        CancellationToken token, bool includeSource = false)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("报告暂存位置不可写。");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var channel = Channel.CreateBounded<ReportEvidenceRecord>(new BoundedChannelOptions(64)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        void Put(ReportEvidenceRecord record) => channel.Writer.WriteAsync(record, stop.Token).AsTask().GetAwaiter().GetResult();
        var producer = Task.Run(async () =>
        {
            try
            {
                await StreamHistoricalEvidenceAsync(request, () => Put(new(true)),
                    (offset, length, roots, block, start, location) => Put(EvidenceRecord(offset, length, roots, block, start, location)), stop.Token,
                    (hit, ids) => Put(GroupedEvidenceRecord(hit, ids)), includeSource ? PutSource : null,
                    includeSource ? ranges => Put(new(false, Ranges: ranges.Select(range => new ReportSourceRange(range.Offset, range.Length)).ToArray())) : null).ConfigureAwait(false);
                channel.Writer.TryComplete();
            }
            catch (Exception error) { channel.Writer.TryComplete(error); throw; }
        }, CancellationToken.None);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var batch = new MemoryStream(65536);
            long total = 0;
            await foreach (var record in channel.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                var line = JsonSerializer.SerializeToUtf8Bytes(record, Protocol.Json);
                await batch.WriteAsync(line, stop.Token).ConfigureAwait(false);
                batch.WriteByte((byte)'\n');
                if (batch.Length >= 65536) await FlushAsync().ConfigureAwait(false);
            }
            await producer.ConfigureAwait(false);
            await FlushAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(total, Convert.ToHexString(hash.GetHashAndReset()));

            async Task FlushAsync()
            {
                if (batch.Length == 0) return;
                var bytes = batch.GetBuffer().AsMemory(0, checked((int)batch.Length));
                hash.AppendData(bytes.Span);
                await destination.WriteAsync(bytes, stop.Token).ConfigureAwait(false);
                total = checked(total + bytes.Length);
                batch.SetLength(0);
            }
        }
        catch
        {
            stop.Cancel();
            try { await producer.ConfigureAwait(false); } catch (Exception) { }
            throw;
        }

        void PutSource(ReadOnlyMemory<char> source)
        {
            while (!source.IsEmpty)
            {
                stop.Token.ThrowIfCancellationRequested();
                var length = Math.Min(source.Length, 8192);
                var bytes = new byte[length * 2];
                for (var index = 0; index < length; index++)
                    BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(index * 2), source.Span[index]);
                Put(new(false, Source: bytes));
                source = source[length..];
            }
        }
    }

    private static ReportEvidenceRecord EvidenceRecord(long offset, int length, ulong roots, string block, int start, string? location)
    {
        if (offset < 0 || length < 1 || offset > long.MaxValue - length || roots == 0 ||
            start < 0 || start > block.Length - length) throw new InvalidDataException("报告位置无法确认。");
        var first = Math.Max(0, start - 400);
        var end = Math.Min(block.Length, start + length + 400);
        if (first > 0 && char.IsLowSurrogate(block[first]) && char.IsHighSurrogate(block[first - 1])) first--;
        if (end < block.Length && end > 0 && char.IsHighSurrogate(block[end - 1]) && char.IsLowSurrogate(block[end])) end++;
        if (first == 0 && char.IsLowSurrogate(block[first]) && first < start) first++;
        if (end == block.Length && char.IsHighSurrogate(block[end - 1]) && end > start + length) end--;
        var word = block.Substring(start, length);
        var context = block[first..end];
        if (!PreviewLayoutContract.WellFormed(word) || !PreviewLayoutContract.WellFormed(context))
            throw new InvalidDataException("报告文字无法完整读取。");
        return new(false, offset, length, roots, word, offset - start + first, context, Location: location);
    }

    private static ReportEvidenceRecord GroupedEvidenceRecord(HitNavigationLocation hit, string[] ids)
    {
        ulong Roots(string[] values)
        {
            ulong roots = 0;
            foreach (var id in values)
            {
                var index = Array.FindIndex(ids, candidate => string.Equals(candidate, id, StringComparison.Ordinal));
                if (index < 0 || (roots & (1UL << index)) != 0) throw new InvalidDataException("报告规则归属无法确认。");
                roots |= 1UL << index;
            }
            return roots;
        }
        var alternative = hit.Alternative is { } other
            ? new ReportEvidenceAlternative(other.Offset, other.Length, Roots(other.RuleIds), other.Word, other.ContextOffset, other.ContextText, other.Location)
            : null;
        return new(false, hit.Offset, hit.Length, Roots(hit.RuleIds), hit.Word, hit.ContextOffset, hit.ContextText, alternative, hit.Location);
    }
}
