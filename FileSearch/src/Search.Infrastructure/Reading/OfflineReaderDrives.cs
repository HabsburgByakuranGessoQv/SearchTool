using Search.Infrastructure.Files;

namespace Search.Infrastructure.Reading;

internal static class OfflineReaderDrives
{
    internal static string For(string assets,string scratch,string? input = null)
    {
        var drives=new SortedSet<char>();
        void Add(string path)
        {
            var root=Path.GetPathRoot(Path.GetFullPath(path)) ?? throw new IOException("无法确认读取组件所在磁盘。");
            var local=LocalSourcePathPolicy.Validate(root);
            if(local.Length<2 || !char.IsAsciiLetter(local[0]) || local[1]!=':')throw new IOException("无法确认读取组件所在磁盘。");
            drives.Add(char.ToUpperInvariant(local[0]));
        }
        foreach(var path in new[]{assets,scratch,Environment.SystemDirectory}) Add(path);
        if (input is not null) Add(input);
        foreach(var path in new[]{Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)})
        {
            if(string.IsNullOrEmpty(path))continue;
            try {Add(path);}
            catch(Exception error) when(error is ArgumentException or IOException or UnauthorizedAccessException) { }
        }
        return new string(drives.ToArray());
    }
}
