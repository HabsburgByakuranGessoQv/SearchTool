using Search.Client;

namespace Search.Cli;

internal static class CliLocalInput
{
    internal static async Task<byte[]> ReadAsync(string path, int maximumBytes, CancellationToken token)
    {
        if (maximumBytes is < 1 or > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        var local = LocalEndpoint.ValidateDataDirectory(path);
        await using var input = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        if (input.Length < 1 || input.Length > maximumBytes) throw new ArgumentException("CLI输入文件为空或超过容量。");
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (input.ReadByte() != -1) throw new IOException("读取期间CLI输入文件长度发生变化。");
        token.ThrowIfCancellationRequested();
        return bytes;
    }
}
