using System.Globalization;
using Search.Client;
using Search.Contracts;

namespace Search.Cli;

internal sealed record CliCommand(string Verb, string DataDirectory, string? Id, ScanRequest? Request,
    string? CommandId, int WaitSeconds, int Limit, ResultView View, string? InputFile = null, bool StartHost = false,
    CliResultFormat Format = CliResultFormat.JsonLines)
{
    internal static string DefaultDataDirectory =>
#if SEARCHTOOL_EXPLICIT_CLI_DATA
        "";
#else
        LocalEndpoint.DefaultDataDirectory;
#endif

    internal static CliCommand Parse(string[] args)
    {
        if (args.Length == 0 || args is ["--help"] or ["help"]) return new("help", "", null, null, null, 0, 0, ResultView.All);
        if (args.Length > (args[0] == "search" ? 540 : 140) || args.Any(value => value.Length > 32768 || value.Contains('\0'))) throw Invalid();
        if (args[0] == "hits") return CliHitReport.Parse(args);
        if (args[0] == "examples") return CliRuleExamples.Parse(args);
        if (args[0] is "host-exit-if-idle" or "host-exit-status") return CliHostExit.Parse(args);
        if (args[0] is "index-build" or "index-receipt" or "index-operation" or "index-cancel" or "index-definition")
            return CliIndexCommands.Parse(args);
        var verb = args[0];
        if (verb is not ("search" or "status" or "receipt" or "results" or "indexes" or "pause" or "resume" or "stop")) throw Invalid();
        string? id = null, commandId = null, text = null, conditions = null;
        var data = DefaultDataDirectory;
        var roots = new List<string>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        var wait = 0; var limit = 1000; var view = ResultView.All; var matchCase = false; var recursive = true; var startHost = false;
        var format = CliResultFormat.JsonLines;
        for (var index = 1; index < args.Length; index++)
        {
            var name = args[index];
            if (name is "--match-case" or "--no-subfolders" or "--start-host")
            {
                if (verb != "search" || !seen.Add(name)) throw Invalid();
                if (name == "--match-case") matchCase = true; else if (name == "--no-subfolders") recursive = false; else startHost = true;
                continue;
            }
            if (!name.StartsWith("--", StringComparison.Ordinal))
            {
                if (id is not null || verb is not ("status" or "receipt" or "results" or "pause" or "resume" or "stop")) throw Invalid();
                id = Key(name); continue;
            }
            if (index + 1 >= args.Length || name != "--root" && !seen.Add(name)) throw Invalid();
            var value = args[++index];
            switch (name)
            {
                case "--data": data = LocalEndpoint.ValidateDataDirectory(value); break;
                case "--conditions" when verb == "search": conditions = LocalEndpoint.ValidateDataDirectory(value); break;
                case "--root" when verb == "search":
                    if (roots.Count >= ScanPathTextContract.MaximumRoots) throw Invalid();
                    roots.Add(LocalEndpoint.ValidateDataDirectory(value)); break;
                case "--text" when verb == "search":
                    if (value.Length is < 1 or > 1024 || !PreviewLayoutContract.WellFormed(value)) throw Invalid();
                    text = value; break;
                case "--command-id" when verb == "search": commandId = Key(value); break;
                case "--wait" when verb == "search": wait = Number(value, 1, 3600); break;
                case "--limit" when verb == "results": limit = Number(value, 1, 100000); break;
                case "--format" when verb == "results":
                    format = value switch { "jsonl" => CliResultFormat.JsonLines, "csv" => CliResultFormat.Csv,
                        "tsv" => CliResultFormat.Tsv, "html" => CliResultFormat.Html, _ => throw Invalid() }; break;
                case "--view" when verb == "results":
                    view = value switch { "all" => ResultView.All, "found" => ResultView.Found, "issues" => ResultView.Issues,
                        "undetermined" => ResultView.Undetermined, _ => throw Invalid() }; break;
                default: throw Invalid();
            }
        }
        if (verb is "status" or "receipt" or "results" or "pause" or "resume" or "stop" && id is null || verb == "search" && roots.Count == 0 && conditions is null) throw Invalid();
        if (conditions is not null && (roots.Count != 0 || text is not null || seen.Contains("--match-case") || seen.Contains("--no-subfolders"))) throw Invalid();
        ScanRequest? request = verb == "search" && conditions is null ? new() { Roots = roots.Distinct(StringComparer.Ordinal).ToArray(),
            IncludeSubfolders = recursive, MatchCase = matchCase, Content = text is null ? null : new() { Words = [text] } } : null;
        return new(verb, data, id, request, verb == "search" ? commandId ?? Guid.NewGuid().ToString("N") : null, wait, limit, view, conditions, startHost, format);
    }
    private static string Key(string value)
    {
        StartControlContract.ValidateKey(value);
        return value;
    }
    private static int Number(string value, int minimum, int maximum) => int.TryParse(value, NumberStyles.None,
        CultureInfo.InvariantCulture, out var result) && result >= minimum && result <= maximum ? result : throw Invalid();
    private static ArgumentException Invalid() => new("命令参数无效。请运行 Search.Cli --help；未知、重复或不适用的参数不会被忽略。");
}
