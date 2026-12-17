namespace Search.Infrastructure.Reading;

internal enum ReaderAssetPurpose { Java, TextWorker, FilterWorker, LinkWorker, Converter, NativeTextWorker }

internal enum ReaderAssetScope { Full, Java, Managed, NativeText }

internal static class ReaderAssetLayout
{
    private const int DigestLength = 64;
    private const string JavaSuffix = "-J", ManagedSuffix = "-M", NativeTextSuffix = "-T";
    internal const string NativeTextMarker = "text-worker/native-worker.v1";
    internal const string NativeTextExecutable = "text-worker/Search.ReadWorker.exe";
    internal const string NativeTextMarkerContent = "SearchTool.ReadWorker.Native.v1\n";
    internal const string ParserJarName = "tika-app-3.3.3.jar";
    internal const int MaximumPublicationNameLength = DigestLength + 2;

    internal static bool CanStoreCompressed(string path) => path == ParserJarName || path.StartsWith("jre/", StringComparison.Ordinal);

    internal static ReaderAssetScope ScopeFor(ReaderAssetPurpose purpose) => purpose switch
    {
        ReaderAssetPurpose.Java => ReaderAssetScope.Java,
        ReaderAssetPurpose.TextWorker or ReaderAssetPurpose.FilterWorker or ReaderAssetPurpose.LinkWorker => ReaderAssetScope.Managed,
        ReaderAssetPurpose.NativeTextWorker => ReaderAssetScope.NativeText,
        ReaderAssetPurpose.Converter => ReaderAssetScope.Full,
        _ => throw new ArgumentOutOfRangeException(nameof(purpose))
    };

    internal static string PublicationName(string sourceDigest, ReaderAssetPurpose purpose) =>
        PublicationName(sourceDigest, ScopeFor(purpose));

    internal static string PublicationName(string sourceDigest, ReaderAssetScope scope) => scope switch
    {
        ReaderAssetScope.Full => sourceDigest,
        ReaderAssetScope.Java => sourceDigest + JavaSuffix,
        ReaderAssetScope.Managed => sourceDigest + ManagedSuffix,
        ReaderAssetScope.NativeText => sourceDigest + NativeTextSuffix,
        _ => throw new ArgumentOutOfRangeException(nameof(scope))
    };

    internal static bool TryGetSourceDigest(string publicationName, out string sourceDigest) =>
        TryParsePublicationName(publicationName, out sourceDigest, out _);

    internal static bool TryParsePublicationName(string name, out string sourceDigest, out ReaderAssetScope scope)
    {
        sourceDigest = "";
        scope = ReaderAssetScope.Full;
        if (name.Length is not (DigestLength or MaximumPublicationNameLength)) return false;
        foreach (var c in name.AsSpan(0, DigestLength))
            if (c is not (>= '0' and <= '9' or >= 'A' and <= 'F')) return false;
        if (name.Length == MaximumPublicationNameLength)
        {
            if (name.EndsWith(JavaSuffix, StringComparison.Ordinal)) scope = ReaderAssetScope.Java;
            else if (name.EndsWith(ManagedSuffix, StringComparison.Ordinal)) scope = ReaderAssetScope.Managed;
            else if (name.EndsWith(NativeTextSuffix, StringComparison.Ordinal)) scope = ReaderAssetScope.NativeText;
            else return false;
        }
        sourceDigest = name[..DigestLength];
        return true;
    }

    internal static bool Includes(ReaderAssetScope scope, string path)
    {
        bool In(string directory) => path.StartsWith(directory, StringComparison.OrdinalIgnoreCase);
        bool Is(string file) => path.Equals(file, StringComparison.OrdinalIgnoreCase);

        return scope switch
        {
            ReaderAssetScope.Full => true,
            ReaderAssetScope.Java => In("jre/") || In("classes/") || In("licenses/") || Is(ParserJarName) ||
                Is("component-lock.json") || Is("temurin-source.json") || Is("READER-NOTICE.md"),
            // The worker projects require Microsoft.NETCore.App; the desktop framework stays in the installed tree.
            ReaderAssetScope.Managed => In("text-worker/") || In("ifilter-worker/") || In("link-worker/") ||
                In("runtime/host/fxr/") || In("runtime/shared/Microsoft.NETCore.App/"),
            ReaderAssetScope.NativeText => In("text-worker/"),
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        };
    }

    // Only selects which verified asset lease to acquire. This metadata probe
    // never grants access or executes a file; the pinned manifest and exact
    // staged tree must still be verified before a worker can be launched.
    internal static bool HasNativeTextMarker(string root)
    {
        var path = Search.Infrastructure.Files.LocalSourcePathPolicy.Validate(Path.Combine(root, NativeTextMarker));
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("Invalid native text worker marker.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static bool ValidNativeTextEntries(IEnumerable<string> paths)
    {
        var items = paths.Where(path => Includes(ReaderAssetScope.NativeText, path)).ToArray();
        return items.Length == 2 && items.Contains(NativeTextMarker, StringComparer.Ordinal) &&
            items.Contains(NativeTextExecutable, StringComparer.Ordinal);
    }
}

// The caller shares the full lease with other purposes when scoped publication is unavailable.
internal sealed class ReaderAssetPurposeFallbackException() : IOException("Reader scope needs the existing full asset lease.");
