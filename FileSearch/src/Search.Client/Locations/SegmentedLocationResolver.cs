using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using System.IO.Enumeration;
using Search.Client.ConditionFiles;
using Search.Contracts;

namespace Search.Client;

public enum LocationSegmentMode { Literal, RegularExpression }
public sealed record LocationPathSegment([property: JsonRequired] string Text,
    [property: JsonRequired] LocationSegmentMode Mode = LocationSegmentMode.Literal, [property: JsonRequired] bool MatchCase = false);

/// <summary>
/// Optional concrete-root preparation, never a whole-path regex and never part of file discovery.
/// A literal local anchor plus explicit components avoids guessing where a regex escape is a path separator.
/// Regex components match whole directory names; unsupported regex constructs fail, not fall back to text.
/// </summary>
public static partial class SegmentedLocationResolver
{
    public const int MaximumSegments = 32;
    public const int MaximumRoots = ScanPathTextContract.MaximumRoots;
    public const int MaximumDefinitions = 8;

    /// <summary>Validate and freeze definitions without inspecting any directory.</summary>
    public static LocationPathSegment[] CopySegments(IEnumerable<LocationPathSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var copy = new List<LocationPathSegment>();
        foreach (var item in segments)
        {
            if (copy.Count == MaximumSegments || item is null) throw new ArgumentException("目录段无效或超过32个。");
            copy.Add(item with { });
        }
        _ = Capture(copy);
        return copy.ToArray();
    }

    public static Task<string[]> ResolveAsync(string anchor, IEnumerable<LocationPathSegment> segments, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return ResolveManyAsync([(anchor, CopySegments(segments))], token);
    }

    public static Task<string[]> ResolveManyAsync(IEnumerable<(string Anchor, LocationPathSegment[] Segments)> definitions, CancellationToken token = default)
        => ResolveManyAsync(definitions, token, null);

    internal static Task<string[]> ResolveManyAsync(IEnumerable<(string Anchor, LocationPathSegment[] Segments)> definitions,
        CancellationToken token, ConditionLocationAccess? access)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(definitions);
        var captured = new List<(string Anchor, Func<string, bool>[] Matchers)>();
        foreach (var definition in definitions)
        {
            if (captured.Count == MaximumDefinitions) throw new ArgumentException("本次和公共组合计最多启用8组分段定义。");
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Anchor);
            if (!Path.IsPathFullyQualified(definition.Anchor)) throw new ArgumentException("分段表达式需要一个明确的本机绝对起始目录。");
            ScanPathTextContract.Validate(definition.Anchor);
            captured.Add((definition.Anchor, Capture(definition.Segments)));
        }
        if (captured.Count == 0) throw new ArgumentException("请至少指定一组分段定义。");
        return Task.Run(() =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var roots = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var definition in captured)
                    foreach (var path in Resolve(definition.Anchor, definition.Matchers, deadline.Token, access))
                        if (roots.Add(path) && roots.Count > MaximumRoots)
                            throw new DesktopConditionLocationException($"分段定义合计超过{MaximumRoots}个位置，未采用部分范围。");
                deadline.Token.ThrowIfCancellationRequested();
                return roots.Order(StringComparer.Ordinal).ToArray();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new DesktopConditionLocationException("分段目录展开超过准备时限，未采用不完整范围。"); }
        }, token);
    }

    private static Func<string, bool>[] Capture(IEnumerable<LocationPathSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var result = new List<Func<string, bool>>(); var characters = 0;
        foreach (var segment in segments)
        {
            if (result.Count == MaximumSegments || segment is null || string.IsNullOrEmpty(segment.Text) ||
                segment.Text.Length > 1024 || segment.Text.Any(char.IsControl) ||
                !PreviewLayoutContract.WellFormed(segment.Text) || (characters += segment.Text.Length) > 8192)
                throw new ArgumentException("分段目录表达式超过限制或包含无效文字。");
            if (segment.Mode == LocationSegmentMode.Literal)
            {
                if (segment.Text is "." or ".." || segment.Text.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
                    segment.Text.EndsWith(' ') || segment.Text.EndsWith('.'))
                    throw new ArgumentException("普通目录段必须是单个目录名，不能跳转目录或包含通配符。");
                var text = segment.Text; var comparison = segment.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                result.Add(name => string.Equals(name, text, comparison));
            }
            else if (segment.Mode == LocationSegmentMode.RegularExpression)
            {
                var options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
                if (!segment.MatchCase) options |= RegexOptions.IgnoreCase;
                // Non-backtracking keeps pathological patterns bounded; no Compiled/dynamic code generation.
                Regex regex;
                try { regex = new Regex("\\A(?:" + segment.Text + ")\\z", options, TimeSpan.FromMilliseconds(100)); }
                catch (NotSupportedException error) { throw new ArgumentException("此单段正则使用了不支持的回溯或条件构造。", error); }
                result.Add(regex.IsMatch);
            }
            else throw new ArgumentException("未知目录段表达式模式。");
        }
        if (result.Count == 0) throw new ArgumentException("请至少指定一个目录段。");
        return result.ToArray();
    }

    private static string[] Resolve(string anchor, Func<string, bool>[] matchers, CancellationToken token, ConditionLocationAccess? access)
    {
        token.ThrowIfCancellationRequested();
        var roots = new HashSet<string>(StringComparer.Ordinal);
        Visit(anchor, 0);
        token.ThrowIfCancellationRequested();
        if (roots.Count == 0) throw new DesktopConditionLocationException("分段目录表达式没有匹配位置，未退回父目录扫描。");
        return roots.Order(StringComparer.Ordinal).ToArray();

        void Visit(string parent, int level)
        {
            token.ThrowIfCancellationRequested();
            access?.Check(parent);
            var local = LocalPath.ValidateSource(parent);
            using var directory = PinDirectory(local);
            RequireDirectory(directory is null ? File.GetAttributes(local) : File.GetAttributes(directory));
            if (directory is not null) access?.CheckOpened(local, directory);
            var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false,
                AttributesToSkip = 0, ReturnSpecialDirectories = false };
            var entries = new FileSystemEnumerable<(string? Name, FileAttributes Attributes)>(local,
                (ref FileSystemEntry entry) => ((entry.Attributes & FileAttributes.Directory) != 0 ? entry.FileName.ToString() : null,
                    entry.Attributes), options);
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Name is null || !matchers[level](entry.Name)) continue;
                if (((uint)entry.Attributes & 0x00040000) != 0)
                    throw new DesktopConditionLocationException("分段匹配的位置尚未在本机完整可用，未采用不完整范围。");
                var path = Path.Combine(local, entry.Name);
                access?.Check(path);
                path = LocalPath.ValidateSource(path);
                var flags = File.GetAttributes(path);
                if ((flags & FileAttributes.Directory) == 0) continue;
                if ((flags & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0)
                    throw new DesktopConditionLocationException("分段匹配包含链接或离线目录，未跟随或下载，也未采用不完整范围。");
                if (level + 1 < matchers.Length) Visit(path, level + 1);
                else if (roots.Add(path) && roots.Count > MaximumRoots)
                {
                    throw new DesktopConditionLocationException($"分段目录展开超过{MaximumRoots}个位置，未采用不完整范围。");
                }
            }
            token.ThrowIfCancellationRequested();
            RequireDirectory(directory is null ? File.GetAttributes(local) : File.GetAttributes(directory));
            LocalPath.ValidateSource(local);
        }
    }
}
