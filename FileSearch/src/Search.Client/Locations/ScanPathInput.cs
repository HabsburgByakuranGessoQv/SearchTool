using System.Text;
using System.Runtime.InteropServices;
using Search.Contracts;

namespace Search.Client;

/// <summary>Preserves quoted absolute paths and resolves other user-entered variables once.</summary>
public static class ScanPathInput
{
    // Stored percent characters and semicolons are literal here.
    internal static string ConcretePath(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        ScanPathTextContract.Validate(value);
        if (value.Length > 32767 || value.Any(char.IsControl)) throw new ArgumentException("位置无效或过长。");
        var path = value.Replace('/', '\\');
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).IndexOfAny('*', '?', '"') >= 0 || path.AsSpan(2).IndexOf(':') >= 0)
            throw new ArgumentException("请填写本机磁盘的完整位置，不使用设备位置或通配表达式。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static string[] ExpandMany(string path) => ExpandMany(path, Environment.GetLogicalDrives, LocalPath.IsLocalDriveRoot);

    internal static string[] ExpandMany(string path, Func<string[]> getDrives, Func<string, bool> isLocal,
        string? applicationFolder = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Length > 32767 || path.Contains('\0')) throw new ArgumentException("位置过长或包含无效文字。");
        var input = path.Length >= 2 && path[0] == '"' && path[^1] == '"' ? path[1..^1] : path;
        const string macro = "$(AllLocalDrives)";
        if (!input.StartsWith(macro, StringComparison.OrdinalIgnoreCase))
        {
            var expanded = ExpandHere(path);
            if (input.Length > 2 && input[0] == '%' && input[^1] == '%' && input.IndexOf('%', 1) == input.Length - 1 && expanded.Contains(';'))
            {
                var paths = SplitAbsolutePathList(expanded);
                // Only split an unambiguous list of absolute paths. A semicolon can also
                // be part of one ordinary Windows filename.
                if (paths is { Length: > 1 })
                {
                    if (paths.Length > 256) throw new ArgumentException("位置列表过多，请减少后重试。");
                    return paths;
                }
            }
            return [expanded];
        }
        var suffix = input[macro.Length..];
        if (suffix.Length > 0 && suffix[0] is not ('\\' or '/')) throw new ArgumentException("位置写法无效，请检查后重试。");
        var expandedSuffix = ExpandHere("x" + suffix)[1..].Replace('/', '\\');
        var output = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in getDrives())
        {
            if (root.Length != 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\')
                throw new IOException("无法读取完整的本机磁盘列表，请重试。");
            if (!seen.Add(root) || !isLocal(root)) continue;
            var value = root + expandedSuffix.TrimStart('\\');
            if (value.Length > 32767) throw new ArgumentException("展开后的位置过长。");
            output.Add(value);
        }
        if (output.Count == 0) throw new IOException("没有可用的本机磁盘，请选择具体位置。");
        return output.ToArray();

        string ExpandHere(string value) => applicationFolder is null ? Expand(value) : Expand(value, GetDownloadsFolder, () => applicationFolder);
    }

    private static string[]? SplitAbsolutePathList(string value)
    {
        var parts = new List<string>();
        var start = 0; var quoted = false;
        for (var index = 0; index <= value.Length; index++)
        {
            if (index < value.Length && value[index] == '"') { quoted = !quoted; continue; }
            if (index < value.Length && (value[index] != ';' || quoted)) continue;
            if (quoted) return null;
            var part = value[start..index].Trim();
            if (part.Length >= 2 && part[0] == '"' && part[^1] == '"') part = part[1..^1];
            if (part.Contains('"') || !Path.IsPathFullyQualified(part)) return null;
            parts.Add(part); start = index + 1;
        }
        return parts.ToArray();
    }

    private static readonly IReadOnlyDictionary<string, Environment.SpecialFolder> LocalFolders =
        new Dictionary<string, Environment.SpecialFolder>(StringComparer.OrdinalIgnoreCase)
        {
            ["AdministrativeTools"] = Environment.SpecialFolder.AdminTools,
            ["ApplicationData"] = Environment.SpecialFolder.ApplicationData,
            ["CommonAdminTools"] = Environment.SpecialFolder.CommonAdminTools,
            ["CommonApplicationData"] = Environment.SpecialFolder.CommonApplicationData,
            ["CommonDesktopFolder"] = Environment.SpecialFolder.CommonDesktopDirectory,
            ["CommonDocuments"] = Environment.SpecialFolder.CommonDocuments,
            ["CommonDocumentTemplates"] = Environment.SpecialFolder.CommonTemplates,
            ["CommonFavourites"] = Environment.SpecialFolder.Favorites,
            ["CommonMyMusic"] = Environment.SpecialFolder.CommonMusic,
            ["CommonMyPictures"] = Environment.SpecialFolder.CommonPictures,
            ["CommonMyVideo"] = Environment.SpecialFolder.CommonVideos,
            ["CommonProgramFiles"] = Environment.SpecialFolder.CommonProgramFiles,
            ["CommonProgramsGroup"] = Environment.SpecialFolder.CommonPrograms,
            ["CommonStartMenu"] = Environment.SpecialFolder.CommonStartMenu,
            ["CommonStartup"] = Environment.SpecialFolder.CommonStartup,
            ["DesktopFolder"] = Environment.SpecialFolder.DesktopDirectory,
            ["DocumentTemplates"] = Environment.SpecialFolder.Templates,
            ["Favourites"] = Environment.SpecialFolder.Favorites,
            ["Fonts"] = Environment.SpecialFolder.Fonts,
            ["LocalApplicationData"] = Environment.SpecialFolder.LocalApplicationData,
            ["MyDocuments"] = Environment.SpecialFolder.MyDocuments,
            ["MyMusic"] = Environment.SpecialFolder.MyMusic,
            ["MyPictures"] = Environment.SpecialFolder.MyPictures,
            ["MyVideo"] = Environment.SpecialFolder.MyVideos,
            ["Profile"] = Environment.SpecialFolder.UserProfile,
            ["ProgramFiles"] = Environment.SpecialFolder.ProgramFiles,
            ["ProgramsGroup"] = Environment.SpecialFolder.Programs,
            ["Recent"] = Environment.SpecialFolder.Recent,
            ["SendTo"] = Environment.SpecialFolder.SendTo,
            ["StartMenu"] = Environment.SpecialFolder.StartMenu,
            ["Startup"] = Environment.SpecialFolder.Startup,
            ["SystemFolder"] = Environment.SpecialFolder.System,
            ["WindowsFolder"] = Environment.SpecialFolder.Windows
        };
    private static readonly IReadOnlyDictionary<string, Environment.SpecialFolder> LocalFolderDrives =
        new Dictionary<string, Environment.SpecialFolder>(StringComparer.OrdinalIgnoreCase)
        {
            ["ApplicationDataDrive"] = Environment.SpecialFolder.ApplicationData,
            ["MyDocumentsDrive"] = Environment.SpecialFolder.MyDocuments,
            ["WindowsInstallDrive"] = Environment.SpecialFolder.Windows
        };

    public static string Expand(string path) => Expand(path, GetDownloadsFolder, () => AppContext.BaseDirectory);

    internal static string Expand(string path, Func<string> getDownloadsFolder) => Expand(path, getDownloadsFolder, () => AppContext.BaseDirectory);

    internal static string Expand(string path, Func<string> getDownloadsFolder, Func<string> getApplicationFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(getDownloadsFolder);
        ArgumentNullException.ThrowIfNull(getApplicationFolder);
        if (path.Length > 32767 || path.Contains('\0')) throw new ArgumentException("位置过长或包含无效文字。");
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"')
        {
            path = path[1..^1];
            if (Path.IsPathFullyQualified(path)) return path;
        }
        var result = new StringBuilder();
        var start = 0;
        if (path.StartsWith("$(", StringComparison.Ordinal))
        {
            var end = path.IndexOf(')', 2);
            if (end < 3 || end + 1 < path.Length && path[end + 1] is not ('\\' or '/'))
                throw new ArgumentException("位置写法无效，请检查后重试。");
            var name = path[2..end];
            var driveOnly = LocalFolderDrives.TryGetValue(name, out var folder);
            var downloads = name.Equals("Downloads", StringComparison.OrdinalIgnoreCase);
            var applicationFolder = name.Equals("FileLocatorAppFolder", StringComparison.OrdinalIgnoreCase);
            var applicationDrive = name.Equals("FileLocatorAppDrive", StringComparison.OrdinalIgnoreCase);
            if (!downloads && !applicationFolder && !applicationDrive && !driveOnly && !LocalFolders.TryGetValue(name, out folder))
                throw new ArgumentException("此位置名称不可用，请选择本机文件夹。");
            var value = downloads ? getDownloadsFolder() : applicationFolder || applicationDrive ? getApplicationFolder() :
                Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
            if (string.IsNullOrEmpty(value) || !Path.IsPathFullyQualified(value) || value.Length > 32767 ||
                value.Replace('/', '\\').StartsWith(@"\\", StringComparison.Ordinal))
                throw new ArgumentException("此位置在当前电脑上不可用，请选择其他文件夹。");
            if (downloads || applicationFolder || applicationDrive) value = LocalPath.ValidateSource(value);
            if (driveOnly || applicationDrive) value = Path.GetPathRoot(value) ?? throw new ArgumentException("此位置在当前电脑上不可用，请选择其他文件夹。");
            result.Append(Path.TrimEndingDirectorySeparator(value));
            start = end + 1;
            if (start < path.Length && result[^1] is ('\\' or '/') && path[start] is ('\\' or '/')) start++;
        }
        for (var index = start; index < path.Length;)
        {
            if (path[index] != '%') { result.Append(path[index++]); continue; }
            if (index + 1 < path.Length && path[index + 1] == '%') { result.Append('%'); index += 2; continue; }
            var end = path.IndexOf('%', index + 1);
            if (end < 0 || path.AsSpan(index + 1, end - index - 1).IndexOfAny("\\/:=".AsSpan()) >= 0)
            { result.Append(path[index++]); continue; }
            var name = path[(index + 1)..end];
            var value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrEmpty(value)) throw new ArgumentException($"位置中的 %{(name.Length <= 80 ? name : name[..80] + "…")}% 没有可用值，请填写实际位置。");
            if (result.Length > 32767 - value.Length) throw new ArgumentException("展开后的位置过长。");
            result.Append(value); index = end + 1;
        }
        if (result.Length is 0 or > 32767 || result.ToString().Contains('\0')) throw new ArgumentException("展开后的位置无效或过长。");
        return result.ToString();
    }

    private static string GetDownloadsFolder()
    {
        if (!OperatingSystem.IsWindows()) throw new ArgumentException("此位置在当前电脑上不可用，请选择其他文件夹。");
        var initialized = CoInitializeEx(IntPtr.Zero, 0);
        const int changedMode = unchecked((int)0x80010106);
        if (initialized < 0 && initialized != changedMode) throw new ArgumentException("此位置在当前电脑上不可用，请选择其他文件夹。");
        IntPtr result = IntPtr.Zero;
        try
        {
            var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(in id, 0x00004000, IntPtr.Zero, out result) < 0 || result == IntPtr.Zero)
                throw new ArgumentException("此位置在当前电脑上不可用，请选择其他文件夹。");
            return Marshal.PtrToStringUni(result) ?? throw new ArgumentException("此位置在当前电脑上不可用，请选择其他文件夹。");
        }
        finally
        {
            if (result != IntPtr.Zero) Marshal.FreeCoTaskMem(result);
            if (initialized >= 0) CoUninitialize();
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);
}
