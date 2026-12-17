using Search.Engine;

namespace Search.Application;

// The source remains provisional until its owning replay session is confirmed.
internal sealed class LegacyReportReplayReader(TextReader source, Action<ReadOnlyMemory<char>> observe) : TextReader, ILegacyTextByteLayoutReader
{
    public LegacyTextByteLayout LegacyByteLayout =>
        (source as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;

    public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var read = await source.ReadAsync(buffer, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (read > 0) observe(buffer[..read]);
        return read;
    }

    public override Task<int> ReadAsync(char[] buffer, int index, int count) =>
        ReadAsync(buffer.AsMemory(index, count)).AsTask();
}
