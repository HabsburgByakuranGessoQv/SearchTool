using System.Text;
using Search.Client.ConditionFiles;
using Search.Contracts;

namespace Search.Client;

public sealed record LocationListIssue(int Line, string Reason)
{
    public string? SourcePath { get; init; }
}
public sealed record LocationListResult(string[] Paths, LocationListIssue[] Issues);
public sealed record LocationListSource(string Path, long Bytes, string Sha256);
public sealed record LocationRangeListResult(string[] Included, string[] Excluded, LocationListIssue[] Issues)
{
    public LocationListSource[] Sources { get; init; } = [];
    public FolderPathFilter? FolderFilter { get; init; }
}

public static partial class LocationListReader
{
    public const int MaximumBytes = 1024 * 1024;

    /// <summary>Opt-in mixed input. Direct paths/references must be absolute after macro expansion.</summary>
    public static Task<LocationRangeListResult> ReadExpressionAsync(string expression, FolderExpressionMode folderMode,
        CancellationToken cancellationToken = default)
        => ReadCombinedRangesAsync([], expression, folderMode, cancellationToken);

    public static string PrepareExpression(string expression, FolderExpressionMode folderMode)
    {
        if (!Enum.IsDefined(folderMode)) throw new ArgumentException("未知目录模式。");
        var parts = LocationExpressionTokenizer.Split(expression);
        // Quotes in a boolean operand have defined semantics. In other folder modes, a quoted
        // fragment would ambiguously mean grouping versus literal quotes, so keep it explicit.
        if (parts.Any(part => (part[0] is '+' or '-') && part.Contains('"') && !IsBooleanFilter(part)))
            throw new ArgumentException("混合输入中普通/正则目录过滤不能用引号分组；含引号或分号的文字请使用独立目录条件编辑器。");
        return string.Join("\n", parts);

        bool IsBooleanFilter(string part)
        {
            var expression = part[1..].TrimStart();
            if (expression.StartsWith(":bool:", StringComparison.Ordinal)) return true;
            if (expression.StartsWith(":regex:", StringComparison.Ordinal)) return false;
            return folderMode == FolderExpressionMode.Boolean;
        }
    }

    public static Task<LocationRangeListResult> ReadCombinedRangesAsync(IEnumerable<string> paths, string? expression,
        FolderExpressionMode folderMode, CancellationToken cancellationToken = default)
        => ReadRangesCoreAsync(paths, true, cancellationToken, folderMode, expression);

    internal static Task<LocationRangeListResult> ReadCombinedRangesAsync(IEnumerable<string> paths, string? expression,
        FolderExpressionMode folderMode, ConditionLocationAccess access, CancellationToken cancellationToken)
        => ReadRangesCoreAsync(paths, true, cancellationToken, folderMode, expression, access: access);

    /// <summary>Run a publication while every recursively discovered list remains read-locked.
    /// The callback is never invoked for incomplete input. It must not await user interaction.</summary>
    public static Task<LocationRangeListResult> WithProtectedRangesAsync(IEnumerable<string> paths, string? expression,
        FolderExpressionMode folderMode, Func<LocationRangeListResult, Task> publish, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publish);
        return ReadRangesCoreAsync(paths, true, cancellationToken, folderMode, expression, publish);
    }

    /// <summary>Explicit mixed-range import. Ordinary ReadAsync still rejects all filter prefixes.</summary>
    public static Task<LocationRangeListResult> ReadRangeAsync(string path, CancellationToken cancellationToken = default)
        => ReadFileAsync(path, ScanPathTextContract.MaximumRoots, true, null, cancellationToken);

    /// <summary>All top-level and recursive sources share one captured-text cache and one resource budget.</summary>
    public static async Task<LocationRangeListResult> ReadRangesAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default)
        => await ReadRangesCoreAsync(paths, false, cancellationToken).ConfigureAwait(false);

    /// <summary>One explicitly selected folder mode for the complete recursive operation; no guessing from pattern text.</summary>
    public static Task<LocationRangeListResult> ReadDynamicRangesAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default,
        FolderExpressionMode folderMode = FolderExpressionMode.PlainText)
        => ReadRangesCoreAsync(paths, true, cancellationToken, folderMode);

    private static async Task<LocationRangeListResult> ReadRangesCoreAsync(IEnumerable<string> paths, bool folderFilters, CancellationToken cancellationToken,
        FolderExpressionMode folderMode = FolderExpressionMode.PlainText, string? expression = null,
        Func<LocationRangeListResult, Task>? publish = null, ConditionLocationAccess? access = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(folderMode)) throw new ArgumentException("未知动态清单目录模式。");
        var prepared = expression is null ? null : PrepareExpression(expression, folderMode);
        var copy = new List<string>();
        foreach (var path in paths)
        {
            if (copy.Count == MaximumSources) throw new ArgumentException("一次最多引用32份位置清单。");
            access?.Check(path);
            copy.Add(LocalPath.ValidateSource(path));
        }
        if (copy.Count == 0 && prepared is null) throw new ArgumentException("请至少选择一份位置清单或混合定义。");
        using var session = new ImportSession(ScanPathTextContract.MaximumRoots, cancellationToken, allowExclusions: true,
            allowFolderFilters: folderFilters, folderMode: folderMode, access: access);
        if (prepared is not null) await session.ReadExpressionAsync(prepared).ConfigureAwait(false);
        var result = await session.ReadManyAsync(copy.ToArray()).ConfigureAwait(false);
        var snapshot = new LocationRangeListResult(result.Paths, session.Excluded, result.Issues)
            { Sources = session.SourceSnapshots, FolderFilter = session.FolderFilter };
        if (publish is not null)
        {
            if (snapshot.Issues.Length != 0)
                throw new IOException("无法完整确认动态范围及间接清单来源，未保存条件。请修正清单或另行移除该定义。");
            cancellationToken.ThrowIfCancellationRequested();
            await publish(snapshot).ConfigureAwait(false);
        }
        return snapshot;
    }

    public static async Task<LocationListResult> ReadAsync(string path, int maximumEntries, CancellationToken cancellationToken = default)
    {
        if (maximumEntries is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(maximumEntries));
        var read = await ReadFileAsync(path, maximumEntries, false, null, cancellationToken).ConfigureAwait(false);
        return new(read.Included, read.Issues);
    }

    internal static async Task<LocationRangeListResult> ReadFileAsync(string path, int maximumEntries, bool mixed,
        ConditionLocationAccess? access, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        access?.Check(path);
        using var session = new ImportSession(maximumEntries, cancellationToken, allowExclusions: mixed, access: access);
        var result = await session.ReadAsync(path).ConfigureAwait(false);
        return new(result.Paths, session.Excluded, result.Issues) { Sources = session.SourceSnapshots };
    }

    private static string Decode(byte[] bytes)
    {
        Encoding encoding; var start = 0;
        if (bytes.AsSpan().StartsWith(new byte[] { 255, 254, 0, 0 })) { encoding = new UTF32Encoding(false, false, true); start = 4; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0, 0, 254, 255 })) { encoding = new UTF32Encoding(true, false, true); start = 4; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 255, 254 })) { encoding = new UnicodeEncoding(false, false, true); start = 2; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 254, 255 })) { encoding = new UnicodeEncoding(true, false, true); start = 2; }
        else { encoding = new UTF8Encoding(false, true); if (bytes.AsSpan().StartsWith(new byte[] { 239, 187, 191 })) start = 3; }
        try { return encoding.GetString(bytes, start, bytes.Length - start); }
        catch (DecoderFallbackException) when (start == 0 && encoding is UTF8Encoding)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            try { return Encoding.GetEncoding(54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes); }
            catch (DecoderFallbackException) { throw new IOException("清单文字无法识别，请另存为普通文本后重试。"); }
        }
        catch (DecoderFallbackException) { throw new IOException("清单文字无法识别，请另存为普通文本后重试。"); }
    }
}
