using System.Text;
using System.Threading.Channels;

namespace Search.Application;

internal static class LegacyMergedReportEvidence
{
    // The receiver must discard callbacks if this operation fails or is cancelled.
    internal static async Task<long> StreamAsync(LegacyPositionUnion union, LegacySharedReplay source,
        Action<long, int, ulong, string, int> observe, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(union); ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(observe);
        union.RequireSource(source);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var channel = Channel.CreateBounded<(long Offset, int Length, ulong Roots)>(new BoundedChannelOptions(64)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        var producer = Task.Run(() =>
        {
            try
            {
                var count = union.Merge((offset, length, roots) =>
                {
                    if (offset > source.CharacterCount - length) throw new InvalidDataException("匹配位置超出已确认的正文。");
                    channel.Writer.WriteAsync((offset, length, roots), stop.Token).AsTask().GetAwaiter().GetResult();
                }, stop.Token);
                channel.Writer.TryComplete();
                return count;
            }
            catch (Exception error) { channel.Writer.TryComplete(error); throw; }
        }, CancellationToken.None);
        var buffer = new char[8192];
        var text = new StringBuilder();
        long textStart = 0;
        try
        {
            await using var lease = await source.OpenVerifiedReaderAsync(stop.Token).ConfigureAwait(false);
            var reader = lease.Reader;
            await foreach (var hit in channel.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                stop.Token.ThrowIfCancellationRequested();
                var desiredStart = Math.Max(0, hit.Offset - 400);
                var desiredEnd = Math.Min(source.CharacterCount, checked(hit.Offset + hit.Length + 400));
                var readStart = Math.Max(0, desiredStart - 1);
                var readEnd = Math.Min(source.CharacterCount, desiredEnd + 1);
                if (readStart < textStart) throw new InvalidDataException("匹配位置顺序无法确认。");
                var remove = (int)Math.Min(text.Length, readStart - textStart);
                if (remove != 0) { text.Remove(0, remove); textStart += remove; }
                while (textStart < readStart)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var skipped = await reader.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, readStart - textStart)), stop.Token).ConfigureAwait(false);
                    if (skipped == 0) throw new InvalidDataException("匹配正文上下文不完整。");
                    textStart += skipped;
                }
                while (textStart + text.Length < readEnd)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var read = await reader.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, readEnd - textStart - text.Length)), stop.Token).ConfigureAwait(false);
                    if (read == 0) throw new InvalidDataException("匹配正文上下文不完整。");
                    text.Append(buffer, 0, read);
                }
                char At(long offset) => text[checked((int)(offset - textStart))];
                if (desiredStart > 0 && char.IsLowSurrogate(At(desiredStart)) && char.IsHighSurrogate(At(desiredStart - 1))) desiredStart--;
                if (desiredEnd < source.CharacterCount && desiredEnd > 0 && char.IsHighSurrogate(At(desiredEnd - 1)) && char.IsLowSurrogate(At(desiredEnd))) desiredEnd++;
                if (desiredStart == 0 && char.IsLowSurrogate(At(desiredStart)) && desiredStart < hit.Offset) desiredStart++;
                if (desiredEnd == source.CharacterCount && char.IsHighSurrogate(At(desiredEnd - 1)) && desiredEnd > hit.Offset + hit.Length) desiredEnd--;
                var context = text.ToString(checked((int)(desiredStart - textStart)), checked((int)(desiredEnd - desiredStart)));
                observe(hit.Offset, hit.Length, hit.Roots, context, checked((int)(hit.Offset - desiredStart)));
            }
            var result = await producer.ConfigureAwait(false);
            await lease.ConfirmAsync(stop.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            stop.Cancel();
            try { await producer.ConfigureAwait(false); } catch (Exception) { }
            throw;
        }
        finally { Array.Clear(buffer); text.Clear(); }
    }
}
