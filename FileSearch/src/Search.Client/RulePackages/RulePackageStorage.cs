using System.IO;
using System.Text.Json;
using Search.Client;
using Search.Client.ConditionFiles;
using Search.Contracts;

namespace Search.Client.RulePackages;

internal sealed class RulePackageCleanupException(Exception cause, Exception cleanup)
    : IOException("规则备份未能完成，临时文件清理未确认，请检查保存位置。", new AggregateException(cause, cleanup));

internal static class RulePackageStorage
{
    internal sealed record Contents(RuleSet[] Rules, IReadOnlyDictionary<string, RuleOrganizationInfo>? Organization);

    internal static async Task<RuleSet[]> ReadAsync(string path)
        => RulePackageFile.Decode(await ReadBytesAsync(path, RulePackageFile.MaximumBytes).ConfigureAwait(false));

    internal static async Task<RulePackageBackupFile.Backup> ReadBackupAsync(string path)
        => RulePackageBackupFile.Decode(await ReadBytesAsync(path, RulePackageBackupFile.MaximumBytes).ConfigureAwait(false));

    internal static async Task<Contents> ReadAnyAsync(string path, CancellationToken cancellationToken = default)
        => (await ReadStampedAsync(path, cancellationToken).ConfigureAwait(false)).Contents;

    internal static async Task<(Contents Contents, string Sha256)> ReadStampedAsync(string path, CancellationToken cancellationToken = default)
    {
        var bytes = await ReadBytesAsync(path, RulePackageBackupFile.MaximumBytes, cancellationToken).ConfigureAwait(false);
        var sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        try
        {
            bool isBackup;
            using (var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = Protocol.Json.MaxDepth }))
                isBackup = document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("kind", out _);
            cancellationToken.ThrowIfCancellationRequested();
            if (isBackup)
            {
                var backup = RulePackageBackupFile.Decode(bytes);
                cancellationToken.ThrowIfCancellationRequested();
                return (new(backup.Rules, backup.Organization), sha256);
            }
            var rules = RulePackageFile.Decode(bytes);
            cancellationToken.ThrowIfCancellationRequested();
            return (new(rules, null), sha256);
        }
        catch (JsonException error) { throw new InvalidDataException("规则文件结构无效。", error); }
    }

    private static async Task<byte[]> ReadBytesAsync(string path, int maximumBytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        path = LocalPath.ValidateSource(ShellClient.ValidatePath(path));
        await using var input = ResultSourceFile.OpenRead(path, 65536);
        if (input.Length is < 2 || input.Length > maximumBytes) throw new IOException("规则文件为空或过大。");
        var bytes = new byte[checked((int)input.Length)];
        await input.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (await input.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0) throw new IOException("规则内容包读取期间发生变化。");
        cancellationToken.ThrowIfCancellationRequested();
        return bytes;
    }

    internal static async Task WriteAsync(string path, RuleSet[] rules, string dataDirectory, string applicationDirectory)
    {
        var bytes = RulePackageFile.Encode(rules);
        await WriteBytesAsync(path, bytes, ".fsrules.json", dataDirectory, applicationDirectory).ConfigureAwait(false);
    }

    internal static async Task WriteBackupAsync(string path, RuleSet[] rules,
        IReadOnlyDictionary<string, RuleOrganizationInfo> organization, string dataDirectory, string applicationDirectory)
    {
        var bytes = RulePackageBackupFile.Encode(rules, organization);
        await WriteBytesAsync(path, bytes, ".fsbackup.json", dataDirectory, applicationDirectory).ConfigureAwait(false);
    }

    private static async Task WriteBytesAsync(string path, byte[] bytes, string extension, string dataDirectory, string applicationDirectory)
    {
        var target = LocalPath.Validate(ShellClient.ValidatePath(path));
        if (!target.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) throw new IOException($"请使用{extension}文件名。");
        void Verify()
        {
            ExportTargetPolicy.Validate(target, [], dataDirectory, applicationDirectory);
            if (SaveTargetApproval.Observe(target) is not null) throw new IOException("文件已存在，请另选新文件名，不覆盖原备份。");
        }
        Verify();
        var scratch = LocalPath.Validate(Path.Combine(Path.GetDirectoryName(target)!, ".file-search-rules-" + Guid.NewGuid().ToString("N") + ".tmp"));
        using var temporary = OwnedTemporaryFile.Create(scratch);
        try
        {
            await using (var output = temporary.OpenWrite()) { await output.WriteAsync(bytes).ConfigureAwait(false); output.Flush(flushToDisk: true); }
            Verify(); temporary.Rename(target, replace: false);
        }
        catch (Exception error)
        {
            CleanupAfterFailure(error, temporary.Delete);
            throw;
        }
    }

    internal static void CleanupAfterFailure(Exception cause, Action delete)
    {
        try { delete(); }
        catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
        {
            if (cause is OutOfMemoryException) { cause.Data["RulePackageCleanupFailure"] = cleanup; return; }
            throw new RulePackageCleanupException(cause, cleanup);
        }
    }
}
