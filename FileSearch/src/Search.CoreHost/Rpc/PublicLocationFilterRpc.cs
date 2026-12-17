using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Client.ConditionFiles;
using Search.Contracts;

namespace Search.CoreHost;

internal static class PublicLocationFilterRpc
{
    private sealed record Save([property: JsonRequired] string? ExpectedStamp,
        [property: JsonRequired] PersistentLocationFilter[] Groups);
    private sealed record Restore([property: JsonRequired] CatalogRecoveryEntry[] Files);
    private static readonly JsonSerializerOptions Json = new(Protocol.Json)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static bool IsCatalogCommand(string command) => command is "publicLocationFiltersState" or
        "publicLocationFiltersSave" or "publicLocationFiltersInspect" or "publicLocationFiltersRestore";

    internal static object Run(string directory, RpcRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file = new PersistentLocationFiltersFile(directory);
        switch (request.Command)
        {
            case "publicLocationFiltersState":
                Empty(request.Payload);
                return file.Load();
            case "publicLocationFiltersSave":
            {
                var save = Read<Save>(request.Payload);
                if (save.ExpectedStamp is { } stamp && (stamp.Length != 64 || stamp.Any(c => !char.IsAsciiHexDigitUpper(c))))
                    throw new ArgumentException("公共位置过滤组版本无效，请重新读取。");
                return file.SaveIfUnchanged(new(save.ExpectedStamp, []), save.Groups);
            }
            case "publicLocationFiltersInspect":
                Empty(request.Payload);
                return new { files = file.InspectRecovery().Files };
            case "publicLocationFiltersRestore":
            {
                var restore = Read<Restore>(request.Payload);
                var actual = file.InspectRecovery();
                if (restore.Files is not { Length: > 0 and <= NamedCatalogRecovery.MaximumFiles } || !actual.Files.SequenceEqual(restore.Files))
                    throw new IOException("公共位置过滤组或待确认文件已变化，请重新核对。");
                var saved = file.RestoreEmpty(actual);
                return new { saved.Snapshot, saved.BackupDirectory };
            }
            default: throw new ArgumentException("公共位置过滤组操作无效。");
        }
    }

    private static T Read<T>(JsonElement value)
    {
        try { return value.Deserialize<T>(Json) ?? throw new JsonException(); }
        catch (JsonException error) { throw new ArgumentException("公共位置过滤组请求格式无效。", error); }
    }

    private static void Empty(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any())
            throw new ArgumentException("公共位置过滤组读取请求无效。");
    }
}
