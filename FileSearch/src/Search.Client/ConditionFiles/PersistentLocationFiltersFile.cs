using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Client;
using Search.Contracts;

namespace Search.Client.ConditionFiles;

internal sealed record PersistentFilterSnapshot(string? Stamp, PersistentLocationFilter[] Groups)
{
    internal PersistentFilterSnapshot Copy() => new(Stamp, PersistentLocationFilters.Copy(Groups));
}

// This file owns only the optional catalog. Existing exclusions, preferences, and job databases are untouched.
internal sealed class PersistentLocationFiltersFile(string dataDirectory)
{
    internal const string FileName = "persistent-location-filters.json";
    internal const int MaximumBytes = 256 * 1024;
    private static readonly object Gate = new();
    private readonly string directory = Path.GetFullPath(dataDirectory);
    internal Action? BeforePublish { get; set; }

    internal PersistentFilterSnapshot Load()
    {
        lock (Gate) { return LoadCore(); }
    }

    internal CatalogRecoveryInspection InspectRecovery()
    {
        lock (Gate) { return NamedCatalogRecovery.Inspect(directory, FileName); }
    }

    // Called only after the user reviews the inspection and explicitly confirms empty groups.
    internal CatalogRecoveryResult<PersistentFilterSnapshot> RestoreEmpty(CatalogRecoveryInspection expected)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { format = 6, revision = Guid.NewGuid().ToString("N"), groups = Array.Empty<object>() });
        var saved = Decode(bytes);
        lock (Gate)
        {
            Directory.CreateDirectory(LocalPath.Validate(directory));
            using var writeLock = new FileStream(LocalPath.Validate(Path.Combine(directory, FileName + ".lock")),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var backup = NamedCatalogRecovery.PublishEmpty(expected, directory, FileName, bytes, BeforePublish);
            return new(saved, backup);
        }
    }

    private PersistentFilterSnapshot LoadCore()
    {
        var path = LocalPath.Validate(Path.Combine(directory, FileName));
        byte[] bytes;
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > MaximumBytes) throw Invalid();
            bytes = new byte[checked((int)input.Length)];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw Invalid();
        }
        catch (FileNotFoundException) { return Missing(); }
        catch (DirectoryNotFoundException) { return Missing(); }
        return Decode(bytes);
    }

    internal static PersistentFilterSnapshot Decode(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is <= 0 or > MaximumBytes) throw Invalid();
        try
        {
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            var root = json.RootElement;
            Fields(root, "format", "revision", "groups");
            var format = root.GetProperty("format").GetInt32();
            if (format is not (1 or 2 or 3 or 4 or 5 or 6 or 7) || !IsId(root.GetProperty("revision").GetString())) throw Invalid();
            var groups = root.GetProperty("groups");
            if (groups.ValueKind != JsonValueKind.Array || groups.GetArrayLength() > PersistentLocationFilters.MaximumGroups) throw Invalid();
            var values = new List<PersistentLocationFilter>();
            foreach (var item in groups.EnumerateArray())
            {
                if (format == 1) Fields(item, "id", "name", "enabled", "included", "excluded");
                else if (format == 2) Fields(item, "id", "name", "enabled", "included", "excluded", "folderFilter");
                else if (format == 3) Fields(item, "id", "name", "enabled", "included", "excluded", "folderFilter", "dynamicSources");
                else if (format < 6) Fields(item, "id", "name", "enabled", "included", "excluded", "folderFilter", "dynamicSources", "segmented");
                else Fields(item, "id", "name", "enabled", "included", "excluded", "folderFilter", "dynamicSources", "segmented", "mixedExpression");
                if (format < 7 && item.GetProperty("included").GetArrayLength() > ScanPathTextContract.LegacyMaximumRoots) throw Invalid();
                values.Add(new(item.GetProperty("id").GetString()!, item.GetProperty("name").GetString()!,
                    item.GetProperty("enabled").GetBoolean(), Paths(item.GetProperty("included")), Paths(item.GetProperty("excluded")))
                    { FolderFilter = format == 1 ? null : ReadFolderFilter(item.GetProperty("folderFilter"), format >= 5),
                        DynamicSources = format < 3 ? [] : Paths(item.GetProperty("dynamicSources")),
                        Segmented = format < 4 ? null : ReadSegmented(item.GetProperty("segmented")),
                        MixedExpression = format < 6 ? null : item.GetProperty("mixedExpression").GetString() });
            }
            return new(Convert.ToHexString(SHA256.HashData(bytes)), PersistentLocationFilters.Copy(values));
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        { throw Invalid(error); }
    }

    internal PersistentFilterSnapshot SaveIfUnchanged(PersistentFilterSnapshot expected, IEnumerable<PersistentLocationFilter> groups, Guid? temporaryId = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var original = expected.Copy();
        var values = PersistentLocationFilters.Copy(groups);
        var format = values.Any(value => value.Included.Length > ScanPathTextContract.LegacyMaximumRoots) ? 7 : 6;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { format, revision = Guid.NewGuid().ToString("N"),
            groups = values.Select(value => new { id = value.Id, name = value.Name, enabled = value.Enabled,
                included = value.Included, excluded = value.Excluded, dynamicSources = value.DynamicSources, mixedExpression = value.MixedExpression,
                segmented = value.Segmented is null ? null : new { enabled = value.Segmented.Enabled, anchor = value.Segmented.Anchor,
                    segments = value.Segmented.Segments.Select(part => new { text = part.Text, mode = (int)part.Mode, matchCase = part.MatchCase }) },
                folderFilter = value.FolderFilter is null ? null :
                    new { included = value.FolderFilter.Included, excluded = value.FolderFilter.Excluded, matchCase = value.FolderFilter.MatchCase,
                        mode = (int)value.FolderFilter.Mode } }) });
        var saved = Decode(bytes);
        lock (Gate)
        {
            Directory.CreateDirectory(LocalPath.Validate(directory));
            using var writeLock = new FileStream(LocalPath.Validate(Path.Combine(directory, FileName + ".lock")),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            Confirm(original, LoadCore());
            var path = LocalPath.Validate(Path.Combine(directory, FileName));
            var name = LocalPath.Validate(path + "." + (temporaryId ?? Guid.NewGuid()).ToString("N") + ".tmp");
            OwnedTemporaryFile? owned = null;
            var published = false;
            try
            {
                owned = OwnedTemporaryFile.Create(name);
                using (var output = owned.OpenWrite()) { output.Write(bytes); output.Flush(flushToDisk: true); }
                BeforePublish?.Invoke();
                // Ignore only our own known staging file when the original catalog was absent.
                Confirm(original, LoadCoreIgnoringOwnedMissing(name));
                LocalPath.Validate(path);
                owned.Rename(path, replace: original.Stamp is not null);
                published = true;
                owned.Dispose(); owned = null;
                return saved;
            }
            catch (Exception error)
            {
                if (published) throw new PublicationUncertainException(saved, error);
                if (owned is not null)
                    try { owned.Delete(); }
                    catch (Exception cleanup) when (cleanup is not OutOfMemoryException) { error.Data["PersistentFilters.Cleanup"] = cleanup; }
                throw;
            }
            finally { owned?.Dispose(); }
        }
    }

    private PersistentFilterSnapshot LoadCoreIgnoringOwnedMissing(string owned)
    {
        var path = LocalPath.Validate(Path.Combine(directory, FileName));
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > MaximumBytes) throw Invalid();
            var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw Invalid();
            return Decode(bytes);
        }
        catch (FileNotFoundException) { return Missing(owned); }
    }

    private PersistentFilterSnapshot Missing(string? owned = null)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(LocalPath.Validate(directory), FileName + ".*.tmp"))
                if (!string.Equals(file, owned, StringComparison.Ordinal))
                    throw new CatalogReadException("公共位置过滤组有未确认的保存文件，已保留，请先核对。");
        }
        catch (DirectoryNotFoundException) { }
        return new(null, []);
    }

    private static void Confirm(PersistentFilterSnapshot expected, PersistentFilterSnapshot actual)
    {
        if (expected.Stamp != actual.Stamp) throw new ConflictException();
    }
    private static FolderPathFilter? ReadFolderFilter(JsonElement value, bool hasMode)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (hasMode) Fields(value, "included", "excluded", "matchCase", "mode");
        else Fields(value, "included", "excluded", "matchCase");
        return FolderPathFilterContract.CopySingle(new()
        {
            Included = Paths(value.GetProperty("included")), Excluded = Paths(value.GetProperty("excluded")),
            MatchCase = value.GetProperty("matchCase").GetBoolean(),
            Mode = hasMode ? (FolderExpressionMode)value.GetProperty("mode").GetInt32() : FolderExpressionMode.PlainText
        });
    }
    private static DynamicSegmentedLocation? ReadSegmented(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        Fields(value, "enabled", "anchor", "segments");
        var segments = value.GetProperty("segments");
        if (segments.ValueKind != JsonValueKind.Array || segments.GetArrayLength() is < 1 or > SegmentedLocationResolver.MaximumSegments) throw Invalid();
        var parts = new List<LocationPathSegment>();
        foreach (var part in segments.EnumerateArray())
        {
            Fields(part, "text", "mode", "matchCase");
            parts.Add(new(part.GetProperty("text").GetString()!, (LocationSegmentMode)part.GetProperty("mode").GetInt32(), part.GetProperty("matchCase").GetBoolean()));
        }
        return DynamicSegmentedLocation.Copy(new(value.GetProperty("enabled").GetBoolean(), value.GetProperty("anchor").GetString()!, parts.ToArray()));
    }
    private static bool IsId(string? value) => Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty && id.ToString("N") == value;
    private static string[] Paths(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > PersistentLocationFilters.MaximumPaths) throw Invalid();
        return array.EnumerateArray().Select(value => value.GetString() ?? throw Invalid()).ToArray();
    }
    private static void Fields(JsonElement value, params string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!fields.Contains(property.Name, StringComparer.Ordinal) || !names.Add(property.Name)) throw Invalid();
        if (names.Count != fields.Length) throw Invalid();
    }
    private static CatalogReadException Invalid(Exception? inner = null) => new("公共位置过滤组格式无效，原文件已保留。", inner);
    internal sealed class CatalogReadException(string message, Exception? inner = null) : IOException(message, inner);
    internal sealed class ConflictException() : IOException("公共位置过滤组已被其他操作修改，请重新读取后再保存。");
    internal sealed class PublicationUncertainException(PersistentFilterSnapshot saved, Exception inner)
        : IOException("公共位置过滤组已发布，但关闭状态未确认，请先重新读取，不要重复保存。", inner)
    { internal PersistentFilterSnapshot Saved { get; } = saved.Copy(); }
}

