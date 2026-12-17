using System.Security;
using System.Security.Cryptography;
using Search.Client.ConditionFiles;
using Search.Contracts;

namespace Search.Client;

public static partial class LocationListReader
{
    public const int MaximumSources = 32;
    public const int MaximumDepth = 8;
    public const long MaximumTotalBytes = 8L * 1024 * 1024;
    public const int MaximumLines = 16384;

    private sealed class ImportSession(int maximumEntries, CancellationToken token, bool allowExclusions = false, bool allowFolderFilters = false,
        FolderExpressionMode folderMode = FolderExpressionMode.PlainText, ConditionLocationAccess? access = null) : IDisposable
    {
        private readonly Dictionary<string, string> texts = new(StringComparer.Ordinal);
        private readonly HashSet<string> active = new(StringComparer.Ordinal);
        private readonly List<FileStream> sources = [];
        private readonly List<LocationListSource> snapshots = [];
        internal LocationListSource[] SourceSnapshots => snapshots.ToArray();
        private readonly List<string> paths = [];
        private readonly HashSet<string> seen = new(StringComparer.Ordinal);
        private readonly List<string> excluded = [];
        private readonly HashSet<string> seenExcluded = new(StringComparer.Ordinal);
        internal string[] Excluded => excluded.ToArray();
        private FolderPathFilter? folderFilter;
        internal FolderPathFilter? FolderFilter => FolderPathFilterContract.Copy(folderFilter);
        private readonly List<LocationListIssue> issues = [];
        private long bytesRead;
        private int linesRead;

        internal Task<LocationListResult> ReadAsync(string path) => ReadManyAsync([path]);

        internal async Task<LocationListResult> ReadExpressionAsync(string text)
        {
            await ReadTextAsync(null, text, 0).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(paths.ToArray(), issues.ToArray());
        }

        internal async Task<LocationListResult> ReadManyAsync(string[] initialPaths)
        {
            foreach (var path in initialPaths)
                await ReadListAsync(LocalPath.ValidateSource(path), 1).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (paths.Count == 0 && excluded.Count == 0 && folderFilter is null && issues.Count == 0) throw new IOException("清单中没有位置，请按一行一个位置填写。");
            return new(paths.ToArray(), issues.ToArray());
        }
        private async Task ReadListAsync(string path, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > MaximumDepth) throw Expansion("清单引用超过8层，未采用不完整范围。");
            if (!active.Add(path)) throw Expansion("清单存在循环引用，未采用不完整范围。");
            try
            {
                var text = await TextAsync(path).ConfigureAwait(false);
                await ReadTextAsync(path, text, depth).ConfigureAwait(false);
            }
            finally { active.Remove(path); }
        }

        private async Task ReadTextAsync(string? path, string text, int depth)
        {
                using var lines = new StringReader(text);
                string? line; var number = 0; var nonempty = false;
                while (issues.Count < 16 && (line = lines.ReadLine()) is not null)
                {
                    token.ThrowIfCancellationRequested(); number++;
                    if (++linesRead > MaximumLines) throw Expansion("清单合计超过16384行，未采用不完整范围。");
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    nonempty = true;
                    var input = line.Trim();
                    var reference = input.StartsWith('=');
                    try
                    {
                        if (reference)
                        {
                            var locations = Expand(input[1..].Trim());
                            if (locations.Length != 1) throw new ArgumentException("一次清单引用只能指定一个本机文件。");
                            var nested = Resolve(locations[0], path);
                            await ReadListAsync(nested, depth + 1).ConfigureAwait(false);
                            continue;
                        }
                        if (allowFolderFilters && input[0] is '+' or '-')
                        {
                            AddFolderFilter(input);
                            continue;
                        }
                        var exclusion = allowExclusions && input[0] == '!';
                        if (exclusion) input = input[1..].Trim();
                        else if (input[0] is '+' or '-' or '!')
                            throw new ArgumentException("此行为位置过滤表达式，请使用界面中的排除或目录条件；若为普通文件名，请加双引号。");
                        var target = exclusion ? excluded : paths;
                        var targetSeen = exclusion ? seenExcluded : seen;
                        var limit = exclusion ? 256 : maximumEntries;
                        var additions = new List<string>(); var added = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var expanded in Expand(input))
                        {
                            var value = Resolve(expanded, path);
                            if (!targetSeen.Contains(value) && added.Add(value)) additions.Add(value);
                        }
                        if (target.Count + additions.Count > limit)
                            throw new ArgumentException($"最多添加{limit}个{(exclusion ? "排除" : "扫描")}位置。");
                        foreach (var value in additions) { targetSeen.Add(value); target.Add(value); }
                    }
                    catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or SecurityException)
                    {
                        var reason = error is ArgumentException or ExpansionException ? error.Message.Split(['\r', '\n'])[0] :
                            reference ? "引用清单无法读取，请检查本机位置和权限。" : "这个位置暂时无法访问。";
                        issues.Add(new(number, reason) { SourcePath = path ?? "当前混合表达式" });
                    }
                }
                if (!nonempty) throw Expansion("引用清单为空，请填写位置后重试。");
        }

        private void AddFolderFilter(string input)
        {
            // A per-filter expression prefix is explicit; unprefixed entries keep the selected mode.
            var fragment = input[1..].Trim();
            var mode = folderMode;
            if (fragment.StartsWith(":bool:", StringComparison.Ordinal))
            {
                mode = FolderExpressionMode.Boolean;
                fragment = fragment[6..].Trim();
            }
            else if (fragment.StartsWith(":regex:", StringComparison.Ordinal))
            {
                mode = FolderExpressionMode.RegularExpression;
                fragment = fragment[7..].Trim();
            }
            else if (fragment.StartsWith(":boolre:", StringComparison.Ordinal) ||
                     fragment.StartsWith(":word:", StringComparison.Ordinal) ||
                     fragment.StartsWith(":dos:", StringComparison.Ordinal))
                throw new ArgumentException("此目录条件的表达方式暂不支持，请改用目录条件编辑器。");
            var leaves = folderFilter is null ? new List<FolderPathFilter>() :
                new[] { folderFilter with { Required = null } }.Concat(folderFilter.Required ?? []).ToList();
            var comparer = mode == FolderExpressionMode.PlainText ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            if (input[0] == '+' && leaves.Any(value => value.Included.Length != 0 &&
                (value.Mode != mode || !value.Included.Contains(fragment, comparer))))
                throw new ArgumentException("清单包含多个不同的目录包含条件，暂无法合并；请改在“所在目录条件”中设置。清单未采用。");
            var index = leaves.FindIndex(value => value.Mode == mode && !value.MatchCase);
            var current = index < 0 ? new FolderPathFilter { Mode = mode } : leaves[index];
            var updated = FolderPathFilterContract.CopySingle(input[0] == '+'
                ? current with { Included = current.Included.Append(fragment).Distinct(comparer).ToArray() }
                : current with { Excluded = current.Excluded.Append(fragment).Distinct(comparer).ToArray() });
            if (index < 0) leaves.Add(updated!); else leaves[index] = updated!;
            folderFilter = FolderPathFilterContract.Combine(null, leaves);
        }

        private async Task<string> TextAsync(string path)
        {
            if (texts.TryGetValue(path, out var cached)) return cached;
            if (sources.Count >= MaximumSources) throw Expansion("清单引用超过32份，未采用不完整范围。");
            if (bytesRead >= MaximumTotalBytes) throw Expansion("清单合计读取量超过8MiB，未采用不完整范围。");
            path = LocalPath.ValidateSource(path);
            // Keep every opened source read-locked until the entire import settles.
            // A repeated reference uses the same captured text, not a later file revision.
            var stream = OpenSource(path);
            sources.Add(stream);
            access?.CheckOpened(path, stream.SafeFileHandle);
            if (stream.Length > MaximumBytes) throw Expansion("位置清单过大，请分成较小的清单。");
            using var content = new MemoryStream();
            var buffer = new byte[65536]; int count;
            while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                bytesRead += count;
                if (content.Length + count > MaximumBytes || bytesRead > MaximumTotalBytes)
                    throw Expansion("清单大小超过单份1MiB或合计8MiB限制，未采用不完整范围。");
                content.Write(buffer, 0, count);
            }
            var bytes = content.ToArray();
            var value = Decode(bytes);
            snapshots.Add(new(path, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes))));
            texts.Add(path, value); return value;
        }

        private string[] Expand(string text) => access?.Expand(text) ?? ScanPathInput.ExpandMany(text);

        private string Resolve(string value, string? list)
        {
            if (value.Any(char.IsControl)) throw new ArgumentException("位置包含无效文字。");
            var spelling = value.Replace('/', '\\');
            if (spelling.StartsWith(@"\\", StringComparison.Ordinal) || spelling.StartsWith(@"\??\", StringComparison.Ordinal) ||
                spelling.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择本机的实际文件或文件夹。");
            if (list is null && !Path.IsPathFullyQualified(value))
                throw new ArgumentException("混合输入中的位置及清单引用须为本机绝对路径，或能展开为绝对路径的宏。");
            value = list is null ? Path.GetFullPath(value) : Path.GetFullPath(value, Path.GetDirectoryName(list)!);
            ScanPathTextContract.Validate(value);
            access?.Check(value);
            return LocalPath.ValidateSource(value);
        }
        public void Dispose()
        {
            Exception? failure = null;
            foreach (var stream in sources)
                try { stream.Dispose(); }
                catch (Exception error) when (error is not OutOfMemoryException) { failure ??= error; }
            if (failure is not null) throw new IOException("位置清单读取尚未确认结束，未应用范围。", failure);
        }
        private static ExpansionException Expansion(string message) => new(message);
        private sealed class ExpansionException(string message) : IOException(message);
    }
}
