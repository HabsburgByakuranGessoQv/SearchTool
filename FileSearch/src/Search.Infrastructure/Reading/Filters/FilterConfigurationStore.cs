using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Reading.Filters;

internal sealed record FilterConfigurationSnapshot(string? Stamp, bool Enabled, FilterModuleApproval[] Modules);

// Local review/configuration storage, deliberately NOT an execution authority.
// Restart may display a saved selection but never enables a filter by loading it.
internal sealed class FilterConfigurationStore
{
    private const int MaximumBytes = 256 * 1024;
    private readonly string path;
    private sealed record Document([property: JsonRequired] int Format,
        [property: JsonRequired] bool Enabled, [property: JsonRequired] FilterModuleApproval[] Modules);
    private static readonly JsonSerializerOptions Json = new(Protocol.Json)
    { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, NumberHandling = JsonNumberHandling.Strict };

    internal FilterConfigurationStore(string dataDirectory)
    {
        var directory = LocalSourcePathPolicy.Validate(dataDirectory);
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("IFilter配置目录不存在。");
        path = LocalSourcePathPolicy.Validate(Path.Combine(directory, "ifilter-configuration.json"));
    }
    internal FilterConfigurationSnapshot Read()
    {
        try
        {
            Ordinary(path);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is < 2 or > MaximumBytes) throw new InvalidDataException("IFilter配置大小无效。");
            var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new IOException("IFilter配置读取期间变化。");
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            Shape(document.RootElement);
            var value = document.RootElement.Deserialize<Document>(Json) ?? throw new JsonException("IFilter配置缺失。");
            if (value.Format != 1 || value.Modules is null) throw new InvalidDataException("IFilter配置版本或清单无效。");
            _ = new FilterExecutionPolicy(value.Enabled, value.Modules);
            return new(Convert.ToHexString(SHA256.HashData(bytes)), value.Enabled, value.Modules.ToArray());
        }
        catch (FileNotFoundException) { return new(null, false, []); }
    }
    internal FilterConfigurationSnapshot SaveApproved(string? expectedStamp, bool enabled, FilterModuleApproval[] modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        var copy = modules.ToArray();
        _ = new FilterExecutionPolicy(enabled, copy);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Document(1, enabled, copy), Json);
        if (bytes.Length > MaximumBytes) throw new ArgumentException("IFilter配置超过预算。");
        // Cooperating writers serialize and compare the exact observed bytes. Unknown
        // malformed files are never silently replaced with an empty/default config.
        var lockPath = LocalSourcePathPolicy.Validate(path + ".lock");
        if (File.Exists(lockPath)) Ordinary(lockPath);
        using var gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (Read().Stamp != expectedStamp) throw new IOException("IFilter配置已变化，未覆盖。");
        var temporary = LocalSourcePathPolicy.Validate(path + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { output.Write(bytes); output.Flush(true); }
            if (Read().Stamp != expectedStamp) throw new IOException("IFilter配置在发布前变化，未覆盖。");
            if (expectedStamp is null) File.Move(temporary, path, overwrite: false);
            else
            {
                // Retain the old config as a recoverable backup. Never delete it or
                // select a backup automatically as executable approval.
                var backup = LocalSourcePathPolicy.Validate(path + ".backup-" + Guid.NewGuid().ToString("N"));
                File.Replace(temporary, path, backup, ignoreMetadataErrors: false);
            }
            var actual = Read();
            if (actual.Stamp != Convert.ToHexString(SHA256.HashData(bytes)))
                throw new IOException("IFilter配置发布后的身份无法确认；保持停用，须重新读取。");
            return actual;
        }
        catch
        {
            // Keep an unconfirmed temporary file for inspection; never path-delete a
            // file whose identity may have changed during a failed publication.
            throw;
        }
    }
    private static void Ordinary(string name)
    {
        LocalSourcePathPolicy.Validate(name);
        if ((File.GetAttributes(name) & (FileAttributes.Directory | FileAttributes.ReparsePoint |
            FileAttributes.Device | FileAttributes.Offline)) != 0)
            throw new IOException("IFilter配置不是普通本机文件。");
    }
    private static void Shape(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (property.Name.Length > 32 || !names.Add(property.Name) || names.Count > 8)
                    throw new JsonException("IFilter配置字段无效或重复。");
                Shape(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            if (value.GetArrayLength() > 64) throw new JsonException("IFilter配置清单超限。");
            foreach (var item in value.EnumerateArray()) Shape(item);
        }
        else if (value.ValueKind == JsonValueKind.String && value.GetString()!.Length > 30000)
            throw new JsonException("IFilter配置字段超限。");
    }
}
