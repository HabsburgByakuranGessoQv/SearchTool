using System.Globalization;
using System.Net;
using System.Text.Json;
using Search.Contracts;

namespace Search.Cli;

internal enum CliResultFormat { JsonLines, Csv, Tsv, Html }

// Caller owns stdout and the snapshot. This module never reads a source file,
// launches a converter, mutates evidence or claims a live scan has completed.
internal sealed class CliResultWriter(TextWriter output, CliResultFormat format)
{
    private bool begun, ended;
    private string job = "";
    private long boundary;
    private int count;
    private static readonly string[] Header = ["record", "jobId", "boundary", "view", "total", "count", "truncated",
        "itemId", "path", "size", "modified", "match", "coverage", "matchCount", "countComplete", "reason"];

    internal void Begin(string jobId, long snapshot, ResultView view, long total)
    {
        if (begun || !Enum.IsDefined(format) || snapshot < 0 || total < 0 || string.IsNullOrEmpty(jobId))
            throw new InvalidOperationException("清单快照信息无效。");
        begun = true; job = jobId; boundary = snapshot;
        if (format == CliResultFormat.JsonLines)
            Json(new { kind = "result-snapshot", jobId, boundary, view, total });
        else
        {
            if (format == CliResultFormat.Html)
                output.WriteLine("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; base-uri 'none'; form-action 'none'\"><title>FileSearch文件清单</title></head><body><h1>FileSearch文件清单</h1><p>仅固定结果快照，不代表任务已完成。缺少result-end行表示导出未完成。列值不是可执行公式或链接。</p><table>");
            Row(Header, header: true);
            Row(["result-snapshot", job, Number(boundary), view.ToString(), Number(total), "", "", "", "", "", "", "", "", "", "", ""]);
        }
    }

    internal void Item(ResultItem item)
    {
        EnsureOpen();
        if (item is null || item.JobId != job || item.Sequence > boundary || item.Sequence < 0)
            throw new InvalidDataException("清单项不属于已固定任务快照。");
        if (format == CliResultFormat.JsonLines) Json(new { kind = "item", item });
        else Row(["item", job, Number(boundary), "", "", "", "", item.Id, item.DisplayPath,
            Number(item.Size), item.Modified.ToString("O", CultureInfo.InvariantCulture), item.Match.ToString(),
            item.Coverage.ToString(), Number(item.MatchCount), item.CountComplete ? "true" : "false", item.Reason ?? ""]);
        count = checked(count + 1);
    }

    internal void End(bool truncated)
    {
        EnsureOpen();
        if (format == CliResultFormat.JsonLines) Json(new { kind = "result-end", jobId = job, boundary, count, truncated });
        else
        {
            Row(["result-end", job, Number(boundary), "", "", Number(count), truncated ? "true" : "false", "", "", "", "", "", "", "", "", ""]);
            if (format == CliResultFormat.Html) output.WriteLine("</table></body></html>");
        }
        output.Flush(); ended = true;
    }

    private void EnsureOpen()
    { if (!begun || ended) throw new InvalidOperationException("清单输出阶段无效。"); }
    private void Json(object value) => output.WriteLine(JsonSerializer.Serialize(value, Protocol.Json));
    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    private void Row(string[] values, bool header = false)
    {
        if (values.Length != Header.Length) throw new InvalidOperationException("清单列数无效。");
        if (format == CliResultFormat.Html)
        {
            var tag = header ? "th" : "td";
            output.Write("<tr>");
            foreach (var value in values) { output.Write('<'); output.Write(tag); output.Write('>');
                output.Write(WebUtility.HtmlEncode(value)); output.Write("</"); output.Write(tag); output.Write('>'); }
            output.WriteLine("</tr>");
        }
        else
        {
            var separator = format == CliResultFormat.Csv ? ',' : '\t';
            for (var index = 0; index < values.Length; index++)
            {
                if (index != 0) output.Write(separator);
                output.Write('"'); output.Write(SpreadsheetSafe(values[index]).Replace("\"", "\"\"", StringComparison.Ordinal)); output.Write('"');
            }
            output.Write("\r\n");
        }
    }

    // Prefix spreadsheet-active cells, including whitespace/control-prefixed
    // formulas. Quotes alone are not a formula defense. JSONL retains exact text.
    internal static string SpreadsheetSafe(string value)
    {
        var first = 0;
        while (first < value.Length && (char.IsWhiteSpace(value[first]) || char.IsControl(value[first]) || value[first] == '\ufeff')) first++;
        return first < value.Length && value[first] is '=' or '+' or '-' or '@' ||
            value.Length != 0 && value[0] is '\t' or '\r' or '\n' ? "'" + value : value;
    }
}
