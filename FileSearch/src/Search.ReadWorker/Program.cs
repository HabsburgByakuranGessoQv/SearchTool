namespace Search.Worker;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 2;
        return args switch
        {
            ["mcp-source-hash"] => McpSourceHashWorker.Run(),
            ["mcp-source-hash-pipe", var pipe] => McpSourceHashWorker.RunPipe(pipe),
            ["mcp-source-hash-paced", var pipe] => McpPacedHashWorker.Run(pipe),
            ["mcp-source-text-paced", var pipe] => McpPacedTextWorker.Run(pipe),
            _ => 2
        };
    }
}
