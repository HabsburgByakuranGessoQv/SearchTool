using System.Text.Json;
using Search.Client;
using Search.Contracts;

namespace Search.Cli;

internal static class CliIndexCommands
{
    internal static CliCommand Parse(string[] args)
    {
        var verb = args[0]; var data = CliCommand.DefaultDataDirectory;
        string? file = null, id = null; var wait = 0; var startHost = false; var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 1; index < args.Length; index++)
        {
            var name = args[index];
            if (name == "--start-host")
            {
                if (verb != "index-build" || !seen.Add(name)) throw Invalid();
                startHost = true; continue;
            }
            if (!name.StartsWith("--", StringComparison.Ordinal))
            {
                if (id is not null || verb is "index-build" or "index-receipt" || !BodyIndexDefinitionContract.Id(name)) throw Invalid();
                id = name; continue;
            }
            if (!seen.Add(name) || index + 1 >= args.Length) throw Invalid();
            var value = args[++index];
            switch (name)
            {
                case "--data": data = LocalEndpoint.ValidateDataDirectory(value); break;
                case "--request" when verb is "index-build" or "index-receipt": file = LocalEndpoint.ValidateDataDirectory(value); break;
                case "--wait" when verb == "index-build":
                    if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                        out wait) || wait is < 1 or > 3600) throw Invalid();
                    break;
                default: throw Invalid();
            }
        }
        if (verb is "index-build" or "index-receipt" ? file is null : id is null) throw Invalid();
        return new(verb, data, id, null, null, wait, 0, ResultView.All, file, startHost);
    }

    internal static BodyIndexBuildCommand Decode(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > BodyIndexDefinitionContract.MaximumBytes) throw Invalid();
        if (bytes.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) bytes = bytes[3..];
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 10 });
        return BodyIndexControlContract.ReadBuild(document.RootElement);
    }

    internal static async Task<BodyIndexBuildCommand> ReadAsync(string path, CancellationToken token)
    {
        return Decode(await CliLocalInput.ReadAsync(path, BodyIndexDefinitionContract.MaximumBytes, token).ConfigureAwait(false));
    }

    internal static async Task<int> WaitAsync(SearchClient client, BodyIndexOperationView operation, int seconds,
        Action<object> write, CancellationToken token)
    {
        if (seconds == 0) return 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            while (!operation.ResourcesSettled || operation.Status is BodyIndexOperationStatus.Running or BodyIndexOperationStatus.Cancelling)
            {
                await Task.Delay(1000, stop.Token).ConfigureAwait(false);
                var lookup = await client.ReadBodyIndexCommandAsync(operation.CommandId, stop.Token).ConfigureAwait(false);
                if (lookup.Operation is not { } next) throw new IOException("当前Host无法确认这项索引操作；请保留原请求并用index-receipt核对持久回执。");
                if (next.IndexId != operation.IndexId || next.Kind != operation.Kind) throw new InvalidDataException("索引操作身份发生变化。");
                operation = next;
            }
            write(new { kind = "index-finished", operation });
            return operation.Status == BodyIndexOperationStatus.Completed ? 0 : 3;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && stop.IsCancellationRequested)
        {
            write(new { kind = "index-wait-expired", commandId = operation.CommandId, continuesInHost = true });
            return 4;
        }
    }
    private static ArgumentException Invalid() => new("索引CLI参数或请求无效；需要完整、无重复字段的构建JSON和明确预期代次。请查看--help。");
}
