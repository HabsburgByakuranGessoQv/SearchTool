using System.Globalization;
namespace Search.Contracts;

// Each template entry represents one argument, never a command line to execute through a shell.
public static class ExternalEditorArguments
{
    public static string[] Build(IReadOnlyList<string> template, string file, long? line)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        if (file.Length > 32760 || file.Any(char.IsControl)) throw new ArgumentException("文件位置无效。");
        if (line is <= 0) throw new ArgumentOutOfRangeException(nameof(line));
        if (template.Count is < 1 or > 32) throw new ArgumentException("请检查编辑器的打开参数。");
        var fileCount = 0;
        var result = new string[template.Count];
        for (var i = 0; i < template.Count; i++)
        {
            var part = template[i];
            if (part is null || part.Length > 4096 || part.Any(char.IsControl))
                throw new ArgumentException("请检查编辑器的打开参数。");
            var remainder = part.AsSpan();
            while (true)
            {
                var index = remainder.IndexOf("{file}", StringComparison.Ordinal);
                if (index < 0) break;
                fileCount++;
                remainder = remainder[(index + 6)..];
            }
            if (part.Contains("{line}", StringComparison.Ordinal) && line is null)
                throw new InvalidOperationException("无法确认文件行号，请选择不需要行号的打开方式。");
            result[i] = part.Replace("{line}", line?.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{file}", file, StringComparison.Ordinal);
        }
        if (fileCount != 1) throw new ArgumentException("打开参数需要包含一次文件位置。");
        return result;
    }
}
