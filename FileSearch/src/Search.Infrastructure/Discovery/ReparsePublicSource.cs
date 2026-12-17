using Search.Contracts;

namespace Search.Infrastructure.Discovery;

internal static class ReparsePublicSource
{
    internal static LinkedFileSource FromCompleted(ReparseStoredSource source)
    {
        ReparseStoredSourceCodec.Validate(source);
        var evidence = source.Evidence;
        var origin = evidence.Origin;
        var result = new LinkedFileSource(1, source.ScopePath, source.LinkPath, origin.RelativePath,
            Identity(origin.Scope), Identity(origin.Link), Identity(origin.Directory), Identity(origin.File), origin.Length, evidence.Sha256);
        _ = LinkedFileSourceCodec.Write(result); return result;
    }

    internal static ReparseStoredSource ToExpected(LinkedFileSource source)
    {
        LinkedFileSourceContract.Validate(source);
        var result = new ReparseStoredSource(source.ScopePath, source.LinkPath,
            new(new(Identity(source.ScopeIdentity), Identity(source.LinkIdentity), Identity(source.DirectoryIdentity),
                Identity(source.FileIdentity), source.SourceBytes, source.RelativePath), source.SourceSha256));
        _ = ReparseStoredSourceCodec.Encode(result); return result;
    }

    private static LinkedFileIdentity Identity(ReparseFileIdentity value) => new(value.Volume, value.Low, value.High);
    private static ReparseFileIdentity Identity(LinkedFileIdentity value) => new(value.Volume, value.Low, value.High);
}
