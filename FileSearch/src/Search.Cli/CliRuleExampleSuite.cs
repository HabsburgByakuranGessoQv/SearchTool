using System.Security.Cryptography;
using System.Text.Json;
using Search.Client;
using Search.Contracts;

namespace Search.Cli;

internal sealed record CliExampleSuiteEntry(string RuleId, string ExamplesFile);
internal static class CliRuleExampleSuite
{
    internal const int MaximumManifestBytes = 128 * 1024;
    internal const int MaximumFiles = 256;
    private sealed record Prepared(CliExampleSuiteEntry Entry, RuleTextExampleSet Examples,
        RuleTextEditorRequest Document, string Key, string FileHash, object Interpretation);

    internal static CliExampleSuiteEntry[] Decode(ReadOnlyMemory<byte> bytes, string manifestPath)
    {
        if (bytes.Length is < 2 or > MaximumManifestBytes) throw Invalid();
        if (bytes.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) bytes = bytes[3..];
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
        var root = document.RootElement;
        Fields(root, ["version", "entries"]);
        try
        {
            if (root.GetProperty("version").GetInt32() != 1) throw Invalid();
            var entries = root.GetProperty("entries");
            if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() is < 1 or > MaximumFiles) throw Invalid();
            var directory = Path.GetDirectoryName(LocalEndpoint.ValidateDataDirectory(manifestPath)) ?? throw Invalid();
            var output = new List<CliExampleSuiteEntry>();
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in entries.EnumerateArray())
            {
                Fields(entry, ["ruleId", "examplesFile"]);
                var rule = entry.GetProperty("ruleId").GetString() ?? throw Invalid(); StartControlContract.ValidateKey(rule);
                var file = entry.GetProperty("examplesFile").GetString() ?? throw Invalid();
                if (file.Length is < 1 or > 32767 || file.Contains('\0')) throw Invalid();
                // Drive-relative paths must not inherit a hidden process cwd.
                if (Path.IsPathRooted(file) && !Path.IsPathFullyQualified(file)) throw Invalid();
                var path = LocalEndpoint.ValidateDataDirectory(Path.IsPathFullyQualified(file) ? file : Path.Combine(directory, file));
                if (!paths.Add(path)) throw new ArgumentException("集合清单重复引用相同规范路径，未自动重复核对。");
                output.Add(new(rule, path));
            }
            return output.ToArray();
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or OverflowException)
        { throw new ArgumentException("集合清单字段类型无效。", error); }
    }

    internal static async Task<int> RunAsync(SearchClient client, CliCommand command, Action<object> write, CancellationToken token)
    {
        var manifest = await CliLocalInput.ReadAsync(command.InputFile!, MaximumManifestBytes, token).ConfigureAwait(false);
        var entries = Decode(manifest, command.InputFile!);
        var snapshot = await client.CallAsync<RuleSnapshot>("ruleSnapshot", new { }, token).ConfigureAwait(false);
        var prepared = new List<Prepared>(); var totalBytes = 0; var totalSamples = 0;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var bytes = await CliLocalInput.ReadAsync(entry.ExamplesFile, RuleTextExampleFile.MaximumBytes, token).ConfigureAwait(false);
            totalBytes = checked(totalBytes + bytes.Length);
            if (totalBytes > 16 * 1024 * 1024) throw new ArgumentException("集合清单引用内容超过16MiB，尚未执行核对。");
            var examples = RuleTextExampleFile.Decode(bytes);
            totalSamples = checked(totalSamples + examples.Examples.Length);
            if (totalSamples > 2048) throw new ArgumentException("集合清单合计超过2048样本，尚未执行核对。");
            var (request, key) = CliRuleExamples.Bind(snapshot, entry.RuleId, examples);
            prepared.Add(new(entry, examples, request, key, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                CliRuleExamples.DescribeInterpretation(snapshot.Rules.Single(rule => rule.Id == entry.RuleId), examples.Kind, examples.TextLineEndings)));
        }
        // Every artifact is frozen and every identity validated before the first
        // matcher call. Referenced files are never reloaded mid-run.
        var ledger = new CliExampleSuiteLedger(prepared.Select(item => (item.Entry.RuleId, item.Examples.Examples.Length)).ToArray());
        write(new { kind = "example-suite-start", manifestHash = Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant(),
            files = prepared.Count, samples = totalSamples, maximumSeconds = 300,
            targets = prepared.Select((item, index) => new { index, ruleId = item.Entry.RuleId, item.Examples.Expression,
                item.Examples.Kind, samples = item.Examples.Examples.Length, artifactHash = item.FileHash,
                interpretationKey = item.Key, interpretation = item.Interpretation }).ToArray(),
            scope = "仅核对显式样本的匹配决策；不证明整表次数、定位、导出或历史快照兼容。" });
        var completed = 0;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(300));
        try
        {
            foreach (var item in prepared)
            {
                budget.Token.ThrowIfCancellationRequested();
                ledger.Begin(completed);
                write(new { kind = "example-suite-entry", index = completed, ruleId = item.Entry.RuleId,
                    item.Examples.Expression, item.Examples.Kind, artifactHash = item.FileHash, interpretationKey = item.Key });
                var report = await RuleTextExampleEvaluation.RunAsync(item.Examples, item.Examples.Expression, item.Examples.Kind, item.Key,
                    (expression, samples, cancellation) => client.TrialRuleTextRowAsync(new(item.Document, expression, samples)
                        { TextLineEndings = item.Examples.TextLineEndings }, cancellation), budget.Token).ConfigureAwait(false);
                budget.Token.ThrowIfCancellationRequested();
                foreach (var outcome in report.Outcomes) write(new { kind = "example-suite-outcome", index = completed, outcome });
                ledger.Finish(completed, report); completed++;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
        {
            ledger.Interrupt(cancelled: true);
            write(new { kind = "example-suite-end", completedFiles = ledger.Finished, plannedFiles = prepared.Count,
                complete = false, allPassed = false, summary = ledger.Summary(), wholeTableCountingVerified = false,
                reason = "集合总预算到期，等待当前操作结束后停止；未执行条目不算通过。" });
            return 4;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ledger.Interrupt(error is OperationCanceledException);
            write(new { kind = "example-suite-interrupted", summary = ledger.Summary(), complete = false, allPassed = false,
                wholeTableCountingVerified = false });
            throw;
        }
        write(new { kind = "example-suite-end", completedFiles = ledger.Finished, plannedFiles = prepared.Count,
            complete = ledger.Complete, allPassed = ledger.AllPassed, summary = ledger.Summary(), wholeTableCountingVerified = false });
        return ledger.AllPassed ? 0 : 3;
    }

    private static void Fields(JsonElement value, string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject()) if (!names.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name)) throw Invalid();
        if (seen.Count != names.Length) throw Invalid();
    }
    private static ArgumentException Invalid() => new("正反例集合清单格式无效；须为版本1和明确规则/样本文件条目，最多256项。");
}
