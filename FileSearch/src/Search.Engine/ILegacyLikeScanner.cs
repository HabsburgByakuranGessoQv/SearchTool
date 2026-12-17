namespace Search.Engine;

internal interface ILegacyLikeScanner
{
    bool InvalidUtf16 { get; }
    long Watermark { get; }
    void Append(ReadOnlySpan<char> text, long offset, CancellationToken cancellationToken);
    void Complete(bool complete, CancellationToken cancellationToken);
}
