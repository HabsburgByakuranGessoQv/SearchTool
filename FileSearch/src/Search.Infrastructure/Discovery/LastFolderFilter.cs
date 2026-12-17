namespace Search.Infrastructure.Discovery;

// One entry per discovery walk: exact spelling matters in case-sensitive directories.
internal sealed class LastFolderFilter(Func<string, bool> match)
{
    private string? last;
    private bool result;

    internal bool Matches(string folder)
    {
        if (string.Equals(last, folder, StringComparison.Ordinal)) return result;
        var current = match(folder);
        last = folder;
        result = current;
        return current;
    }
}
