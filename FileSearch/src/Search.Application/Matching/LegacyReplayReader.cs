using Search.Engine;

namespace Search.Application;

/// <summary>Replays captured characters before resuming a borrowed reader. Never owns the source.</summary>
internal sealed class LegacyReplayReader(string prefix, TextReader? source, LegacyTextByteLayout? byteLayout = null) : TextReader, ILegacyTextByteLayoutReader
{
    private readonly StringReader prefixReader = new(prefix);
    private bool prefixEnded;
    private int progressCharacters;
    internal long CharactersRead { get; private set; }
    public LegacyTextByteLayout LegacyByteLayout { get; } = byteLayout ??
        (source as ILegacyTextByteLayoutReader)?.LegacyByteLayout ?? LegacyTextByteLayout.None;

    public override int Read(char[] buffer, int index, int count) => Read(buffer.AsSpan(index, count));

    public override int Read(Span<char> buffer)
    {
        if (buffer.Length == 0) return 0;
        var read = prefixEnded ? 0 : prefixReader.Read(buffer);
        if (read > 0) ReportPrefixProgress(read);
        if (read == 0) { EndPrefix(); read = source?.Read(buffer) ?? 0; }
        CharactersRead = checked(CharactersRead + read);
        return read;
    }

    public override int Read()
    {
        Span<char> buffer = stackalloc char[1];
        return Read(buffer) == 0 ? -1 : buffer[0];
    }

    public override Task<int> ReadAsync(char[] buffer, int index, int count) =>
        ReadAsync(buffer.AsMemory(index, count), CancellationToken.None).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.Length == 0) return 0;
        var read = prefixEnded ? 0 : prefixReader.Read(buffer.Span);
        if (read > 0) ReportPrefixProgress(read);
        if (read == 0)
        {
            EndPrefix();
            cancellationToken.ThrowIfCancellationRequested();
            read = source is null ? 0 : await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        CharactersRead = checked(CharactersRead + read);
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) prefixReader.Dispose();
        base.Dispose(disposing);
    }

    private void ReportPrefixProgress(int read)
    {
        progressCharacters += read;
        if (progressCharacters < 65536) return;
        progressCharacters = 0;
        LegacyReplayProgress.Report();
    }

    private void EndPrefix()
    {
        if (prefixEnded) return;
        prefixEnded = true;
        if (progressCharacters == 0) return;
        progressCharacters = 0;
        LegacyReplayProgress.Report();
    }
}
