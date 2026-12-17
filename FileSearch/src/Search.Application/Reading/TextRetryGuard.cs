using Search.Contracts;

namespace Search.Application;

// Only equal full-byte observations of two failed strict decoders permit an ASCII-prefix pass.
public static class TextRetryGuard
{
    public static bool ConfirmStrictGb(ContentReadSession original, ContentReadSession gb) =>
        original is ITextEncodingRetry { HasUndecodableUnmarkedText: true, SourceStayedStable: true } &&
        gb is ITextEncodingRetry { IsStrictGbRetry: true, SourceStayedStable: true } &&
        gb.Coverage == ReadCoverage.Complete && !gb.SourceChangedDuringRead && SameSource(original, gb);

    public static bool MayReadAsciiPrefix(ContentReadSession original, ContentReadSession gb) =>
        original is ITextEncodingRetry { HasUndecodableUnmarkedText: true, SourceStayedStable: true } &&
        gb is ITextEncodingRetry { IsStrictGbRetry: true, HasCompletedDecoderFailure: true, SourceStayedStable: true } &&
        gb.Coverage == ReadCoverage.Partial && SameSource(original, gb);

    public static bool ConfirmAsciiPrefix(ContentReadSession original, ContentReadSession prefix) =>
        original is ITextEncodingRetry { HasUndecodableUnmarkedText: true, SourceStayedStable: true } &&
        prefix is ITextEncodingRetry { IsAsciiPrefixOnly: true, SourceStayedStable: true } && prefix.Coverage == ReadCoverage.Partial &&
        original.ObservedSourceChanged == prefix.ObservedSourceChanged &&
        SameSource(original, prefix);

    private static bool SameSource(ContentReadSession original, ContentReadSession other) =>
        original.Provider == "text" && other.Provider == "text" &&
        original.SourceHash is { Length: 64 } hash && hash.All(Uri.IsHexDigit) &&
        other.SourceHash is { Length: 64 } otherHash && otherHash.All(Uri.IsHexDigit) &&
        string.Equals(hash, otherHash, StringComparison.OrdinalIgnoreCase);
}
