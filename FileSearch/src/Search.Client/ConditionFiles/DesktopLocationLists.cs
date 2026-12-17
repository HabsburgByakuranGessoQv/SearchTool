using System.Security.Cryptography;
using System.Text;
using Search.Contracts;

namespace Search.Client.ConditionFiles;

internal enum DesktopLocationListKind { Scan, Excluded, Mixed }

internal sealed record DesktopLocationListImport(string? Roots, string? Excluded, int RootsAdded, int ExcludedAdded);

internal static class DesktopLocationLists
{
    private static readonly UTF8Encoding Utf8WithBom = new(true, true);

    internal static async Task<DesktopLocationListImport> ImportAsync(DesktopLocationListKind kind, string path,
        ConditionLocationSpelling spelling, ConditionLocationAccess access, string workingDirectory, CancellationToken token)
    {
        var lines = spelling.Copy();
        var maximum = kind == DesktopLocationListKind.Excluded ? 256 : ScanPathTextContract.MaximumRoots;
        var read = await LocationListReader.ReadFileAsync(path, maximum, kind == DesktopLocationListKind.Mixed, access, token)
            .ConfigureAwait(false);
        if (read.Issues.Length != 0)
        {
            var headline = kind == DesktopLocationListKind.Mixed ? "混合清单未添加任何位置：" : "清单没有添加，请检查以下位置：";
            var issues = read.Issues.Take(5).Select(issue => $"{issue.SourcePath}，第{issue.Line}行：{issue.Reason}");
            var tail = kind != DesktopLocationListKind.Mixed && read.Issues.Length > 5 ? "\n其余问题请一并检查。" : "";
            throw new DesktopConditionLocationException(headline + "\n" + string.Join("\n", issues) + tail);
        }
        var roots = kind == DesktopLocationListKind.Excluded ? (Text: (string?)null, Count: 0) :
            Append(lines.RootsText, lines.LiteralRoots, read.Included, ScanPathTextContract.MaximumRoots, access, workingDirectory);
        var excluded = kind == DesktopLocationListKind.Scan ? (Text: (string?)null, Count: 0) :
            Append(lines.ExcludedText, lines.LiteralExcluded, kind == DesktopLocationListKind.Mixed ? read.Excluded : read.Included,
                256, access, workingDirectory);
        token.ThrowIfCancellationRequested();
        return new(roots.Text, excluded.Text, roots.Count, excluded.Count);
    }

    internal static byte[] Format(DesktopLocationListKind kind, ConditionLocationSpelling spelling,
        ConditionLocationAccess access, string workingDirectory)
    {
        var lines = spelling.Copy();
        var roots = kind == DesktopLocationListKind.Excluded ? [] :
            FormatLines(lines.RootsText, lines.LiteralRoots, ScanPathTextContract.MaximumRoots, access, workingDirectory).ToArray();
        var excluded = kind == DesktopLocationListKind.Scan ? [] :
            FormatLines(lines.ExcludedText, lines.LiteralExcluded, 256, access, workingDirectory).ToArray();
        if (roots.Length + excluded.Length == 0)
            throw new ArgumentException(kind == DesktopLocationListKind.Mixed ? "没有可保存的位置。" : "没有可保存的位置，请先填写位置。");
        var content = string.Join("\r\n", roots.Concat(kind == DesktopLocationListKind.Mixed ? excluded.Select(line => "!" + line) : excluded)) + "\r\n";
        var bom = Utf8WithBom.GetPreamble();
        var length = Utf8WithBom.GetByteCount(content) + bom.Length;
        if (length > LocationListReader.MaximumBytes)
            throw new ArgumentException(kind == DesktopLocationListKind.Mixed ? "混合位置清单过大，请减少位置后重试。" : "位置清单过大，请减少位置后重试。");
        var bytes = new byte[length];
        bom.CopyTo(bytes, 0);
        Utf8WithBom.GetBytes(content, bytes.AsSpan(bom.Length));
        return bytes;
    }

    internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static async Task SaveAsync(string path, byte[] bytes, string dataDirectory, string applicationDirectory,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ConfirmDestination();
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, ".file-search-location-" + Guid.NewGuid().ToString("N") + ".tmp");
        using var staged = OwnedTemporaryFile.Create(temporary);
        try
        {
            await using (var output = staged.OpenWrite())
            {
                await output.WriteAsync(bytes, token).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            ConfirmDestination();
            staged.Rename(path, false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            try { staged.Delete(); }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
            {
                throw new DesktopConditionLocationException("位置清单未保存，临时文件未能清理，请检查保存位置。",
                    new AggregateException(error, cleanup));
            }
            throw;
        }

        void ConfirmDestination()
        {
            if (SaveTargetApproval.Observe(path) is not null)
                throw new DesktopConditionLocationException("此文件已存在，请使用新的文件名保存位置清单。");
            ExportTargetPolicy.Validate(path, [], dataDirectory, applicationDirectory);
        }
    }

    private static (string? Text, int Count) Append(string text, string[]? literalPaths, string[] proposed,
        int maximum, ConditionLocationAccess access, string workingDirectory)
    {
        var literal = (literalPaths ?? []).ToHashSet(StringComparer.Ordinal);
        var existing = InputLines(text, literal).SelectMany(line => Expand(line, literal, access))
            .Select(path => Freeze(path, workingDirectory)).Take(maximum + 1).ToArray();
        var seen = existing.ToHashSet(StringComparer.Ordinal);
        var added = proposed.Where(path => seen.Add(Freeze(path, workingDirectory))).ToArray();
        if (existing.Length + added.Length > maximum)
            throw new ArgumentException($"最多添加{maximum}个位置，请先移除部分位置。");
        if (added.Length == 0) return (text, 0);
        var written = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(line => new[] { line, line.Trim() }).ToHashSet(StringComparer.Ordinal);
        if (added.Any(path => written.Contains(path) && !literal.Contains(path) &&
            !access.Expand(path.Trim()).SequenceEqual([path], StringComparer.Ordinal)))
            throw new ArgumentException("清单位置与已有文字相同但含义不同，请先调整原位置。");
        var separator = text.Length == 0 || text[^1] is '\r' or '\n' ? "" : Environment.NewLine;
        var combined = text + separator + string.Join(Environment.NewLine, added);
        if (combined.Length > 65536 || Encoding.UTF8.GetByteCount(combined) > 128 * 1024)
            throw new ArgumentException("目录列表过大，清单未采用。");
        return (combined, added.Length);
    }

    private static IEnumerable<string> FormatLines(string text, string[]? literalPaths, int maximum,
        ConditionLocationAccess access, string workingDirectory)
    {
        var literal = (literalPaths ?? []).ToHashSet(StringComparer.Ordinal);
        var count = 0;
        foreach (var line in InputLines(text, literal))
        {
            ScanPathTextContract.Validate(line);
            if (line.Any(char.IsControl)) throw new ArgumentException("位置包含无效文字。");
            var paths = Expand(line, literal, access);
            count += paths.Length;
            if (count > maximum) throw new ArgumentException($"展开后最多使用{maximum}个位置，请减少所选位置。");
            var concrete = paths.Select(path => Freeze(path, workingDirectory)).ToArray();
            if (literal.Contains(line) || paths.Any(path => !Path.IsPathFullyQualified(path)))
                foreach (var path in concrete) yield return "\"" + path + "\"";
            else yield return line;
        }
    }

    private static IEnumerable<string> InputLines(string text, HashSet<string> literal) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => literal.Contains(line) || !string.IsNullOrWhiteSpace(line))
            .Select(line => literal.Contains(line) ? line : line.Trim());

    private static string[] Expand(string line, HashSet<string> literal, ConditionLocationAccess access) =>
        literal.Contains(line) ? [line] : access.Expand(line);

    private static string Freeze(string path, string workingDirectory)
    {
        if (!Path.IsPathFullyQualified(path) && Path.IsPathRooted(path))
            throw new ArgumentException("位置请使用明确的本机磁盘路径。");
        return ScanPathInput.ConcretePath(Path.GetFullPath(path, workingDirectory));
    }
}
