using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Search.Contracts;
using Search.Engine;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    internal async Task<ArchiveTransferReceipt> CopyHistoricalTermEvidenceAsync(HitNavigationRequest request, Stream destination,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("关键词报告暂存位置不可写。");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var channel = Channel.CreateBounded<ReportTermEvidenceRecord>(new BoundedChannelOptions(64)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        void Put(ReportTermEvidenceRecord record) => channel.Writer.WriteAsync(record, stop.Token).AsTask().GetAwaiter().GetResult();
        var producer = Task.Run(async () =>
        {
            var definitions = new Dictionary<int, ReportConfiguredTerm>();
            try
            {
                await StreamHistoricalEvidenceAsync(request, () => { definitions.Clear(); Put(new("reset")); },
                    (offset, length, roots, block, start, location) => Put(new("position", Position: EvidenceRecord(offset, length, roots, block, start, location))),
                    stop.Token, (hit, ids) => Put(new("position", Position: GroupedEvidenceRecord(hit, ids))),
                    observeTerms: ObserveTerm).ConfigureAwait(false);
                channel.Writer.TryComplete();
            }
            catch (Exception error) { channel.Writer.TryComplete(error); throw; }

            void ObserveTerm(long offset, int length, ConfiguredMatchTerm term, ulong roots, string block, int start)
            {
                if (term.Slot is < 0 or >= ReportTermEvidenceContract.MaximumTerms || offset < 0 ||
                    length is < 1 or > 32768 || offset > long.MaxValue - length || roots == 0 ||
                    start < 0 || start > block.Length - length)
                    throw new InvalidDataException("关键词位置或条件归属无法确认。");
                var definition = new ReportConfiguredTerm(term.Text, term.Kind switch
                {
                    ConfiguredMatchTermKind.Literal => "literal", ConfiguredMatchTermKind.FuzzyText => "fuzzy",
                    ConfiguredMatchTermKind.LegacyPattern => "legacy-pattern", ConfiguredMatchTermKind.VisualPattern => "visual-pattern",
                    _ => throw new InvalidDataException("关键词类别无法确认。")
                }, term.MatchCase, term.WholeWords, term.MaximumEdits, term.LegacyLikeProfile, term.VisualExpression,
                    term.ReferenceCaseExpression, term.LegacyLineLength, term.Lines?.First, term.Lines?.Last);
                if (definitions.TryGetValue(term.Slot, out var previous))
                {
                    if (previous != definition) throw new InvalidDataException("关键词条件在读取中发生变化。");
                }
                else
                {
                    if (definitions.Count >= ReportTermEvidenceContract.MaximumTerms) throw new IOException("关键词数量超过报告容量。");
                    definitions.Add(term.Slot, definition); Put(new("definition", term.Slot, definition));
                }
                var word = block.Substring(start, length);
                if (!PreviewLayoutContract.WellFormed(word)) throw new InvalidDataException("关键词文字无法完整读取。");
                Put(new("term", term.Slot, Offset: offset, Length: length, Roots: roots, Word: word));
            }
        }, CancellationToken.None);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var batch = new MemoryStream(65536);
            long total = 0;
            await foreach (var record in channel.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                var line = JsonSerializer.SerializeToUtf8Bytes(record, Protocol.Json);
                if (line.Length + 1L > ReportTermEvidenceContract.MaximumBytes - total - batch.Length)
                    throw new IOException("单文件关键词证据超过报告容量，请缩小条件后重新检查。");
                await batch.WriteAsync(line, stop.Token).ConfigureAwait(false); batch.WriteByte((byte)'\n');
                if (batch.Length >= 65536) await FlushAsync().ConfigureAwait(false);
            }
            await producer.ConfigureAwait(false);
            await FlushAsync().ConfigureAwait(false); token.ThrowIfCancellationRequested();
            return new(total, Convert.ToHexString(hash.GetHashAndReset()));

            async Task FlushAsync()
            {
                if (batch.Length == 0) return;
                var bytes = batch.GetBuffer().AsMemory(0, checked((int)batch.Length));
                hash.AppendData(bytes.Span);
                await destination.WriteAsync(bytes, stop.Token).ConfigureAwait(false);
                total = checked(total + bytes.Length); batch.SetLength(0);
            }
        }
        catch
        {
            stop.Cancel();
            try { await producer.ConfigureAwait(false); } catch (Exception) { }
            throw;
        }
    }
}

