using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

public enum ResultScopeKind { All, Filtered, Selected }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResultScopeDefinition
{
    public string SourceJobId { get; init; } = "";
    public long Boundary { get; init; }
    public ResultScopeKind Kind { get; init; }
    public ResultView View { get; init; } = ResultView.Found;
    public string? Filter { get; init; }
    public string[] Extensions { get; init; } = [];
    public string[] Folders { get; init; } = [];
    public string[] RuleIds { get; init; } = [];
    public long Count { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResultFilterRange? Range { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResultTextFilter[]? TextFilters { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResultAnnotationFilter? AnnotationFilter { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IssueGroup? IssueGroup { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResultScopeReference([property: JsonRequired] string Id,
    [property: JsonRequired] string SourceJobId, [property: JsonRequired] long Boundary,
    [property: JsonRequired] ResultScopeKind Kind, [property: JsonRequired] long Count,
    [property: JsonRequired] string Fingerprint);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResultMemberReference([property: JsonRequired] string ItemId, [property: JsonRequired] long Sequence);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BeginResultScopeCommand([property: JsonRequired] string CommandId,
    [property: JsonRequired] ResultScopeDefinition Definition, [property: JsonRequired] string Fingerprint);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AppendResultScopeCommand([property: JsonRequired] string CommandId,
    [property: JsonRequired] long StartOrdinal, [property: JsonRequired] ResultMemberReference[] Members);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SealResultScopeCommand([property: JsonRequired] string CommandId);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResultScopeProgress([property: JsonRequired] ResultScopeReference Scope,
    [property: JsonRequired] long StoredCount, [property: JsonRequired] bool Sealed);

public static class ResultScopeContract
{
    public const int BatchSize = 256;
    public const int MaximumDefinitionBytes = 192 * 1024;
    public const int MaximumAppendBytes = 512 * 1024;

    public static string Describe(ResultScopeReference value)
    {
        var scope = CopyReference(value);
        var name = scope.Kind switch
        {
            ResultScopeKind.All => "所选视图的全部结果", ResultScopeKind.Filtered => "筛选后结果", _ => "已选项目"
        };
        return $"{name} · {scope.Count:N0}项";
    }

    public static ResultScopeDefinition CopyDefinition(ResultScopeDefinition value)
    {
        ArgumentNullException.ThrowIfNull(value);
        ValidateIdentity(value.SourceJobId);
        IssueGroupFilter.Validate(value.IssueGroup, value.View);
        if (value.Boundary < 1 || value.Count < 1 || !Enum.IsDefined(value.Kind) || !Enum.IsDefined(value.View) ||
            value.View == ResultView.Legacy || value.Filter?.Length > 1024 || value.Filter is not null && !PreviewLayoutContract.WellFormed(value.Filter) ||
            value.Extensions is null || value.Extensions.Length > 256 || value.Folders is null || value.Folders.Length > 64 ||
            value.RuleIds is null || value.RuleIds.Length > 64) throw Invalid();
        var copy = value with
        {
            Filter = string.IsNullOrEmpty(value.Filter) ? null : value.Filter.ToUpperInvariant(),
            Extensions = value.Extensions.Select(Extension).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Folders = value.Folders.Select(Folder).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            RuleIds = value.RuleIds.Select(id =>
            {
                if (id is null || id.Length > 256 || !PreviewLayoutContract.WellFormed(id) || id.Length != 0 && string.IsNullOrWhiteSpace(id)) throw Invalid();
                return id;
            }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Range = ResultFilterRange.Normalize(value.Range), TextFilters = ResultTextFilters.Copy(value.TextFilters),
            AnnotationFilter = ResultAnnotationFilters.Copy(value.AnnotationFilter, requireBoundary: true)
        };
        if (copy.Kind is ResultScopeKind.All or ResultScopeKind.Selected &&
            (copy.Filter is not null || copy.Extensions.Length != 0 || copy.Folders.Length != 0 || copy.RuleIds.Length != 0 || copy.Range is not null || copy.TextFilters is not null || copy.AnnotationFilter is not null || copy.IssueGroup is not null) ||
            copy.Kind == ResultScopeKind.Selected && copy.View != ResultView.All ||
            JsonSerializer.SerializeToUtf8Bytes(copy, Protocol.Json).Length > MaximumDefinitionBytes) throw Invalid();
        return copy;
    }

    public static ResultScopeReference CopyReference(ResultScopeReference value)
    {
        ArgumentNullException.ThrowIfNull(value);
        StartControlContract.ValidateKey(value.Id);
        ValidateIdentity(value.SourceJobId);
        if (value.Boundary < 1 || value.Count < 1 || !Enum.IsDefined(value.Kind)) throw Invalid();
        ValidateFingerprint(value.Fingerprint);
        return value with { };
    }

    public static ResultScopeReference Reference(string id, ResultScopeDefinition definition, string fingerprint)
    {
        var copy = CopyDefinition(definition);
        return CopyReference(new(id, copy.SourceJobId, copy.Boundary, copy.Kind, copy.Count, fingerprint));
    }

    public static PageRequest Query(ResultScopeDefinition definition, string? cursor = null)
    {
        var copy = CopyDefinition(definition);
        if (copy.Kind == ResultScopeKind.Selected) throw Invalid();
        return new(copy.SourceJobId, copy.Boundary, cursor, copy.Filter, Extensions: copy.Extensions,
            Folders: copy.Folders, RuleIds: copy.RuleIds, View: copy.View) { Range = copy.Range, TextFilters = copy.TextFilters, AnnotationFilter = copy.AnnotationFilter, IssueGroup = copy.IssueGroup };
    }

    public static string Seed(ResultScopeDefinition definition) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(CopyDefinition(definition), Protocol.Json)));

    // A fixed batch hash chain lets sealing check the complete selection without a long database read.
    public static string AppendFingerprint(string previous, long startOrdinal, IReadOnlyList<ResultMemberReference> members)
    {
        ValidateFingerprint(previous);
        if (startOrdinal < 0 || startOrdinal % BatchSize != 0 || members is null || members.Count is < 1 or > BatchSize)
            throw Invalid();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Convert.FromHexString(previous));
        Span<byte> number = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(number, startOrdinal); hash.AppendData(number);
        foreach (var member in members)
        {
            ValidateMember(member, long.MaxValue);
            var bytes = Encoding.UTF8.GetBytes(member.ItemId);
            BinaryPrimitives.WriteInt64LittleEndian(number, bytes.Length); hash.AppendData(number);
            hash.AppendData(bytes);
            BinaryPrimitives.WriteInt64LittleEndian(number, member.Sequence); hash.AppendData(number);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static string Fingerprint(ResultScopeDefinition definition, IReadOnlyList<ResultMemberReference>? members = null,
        CancellationToken cancellationToken = default)
    {
        var copy = CopyDefinition(definition);
        var fingerprint = Seed(copy);
        if (copy.Kind != ResultScopeKind.Selected)
        {
            if (members is { Count: > 0 }) throw Invalid();
            return fingerprint;
        }
        if (members is null || members.Count != copy.Count) throw Invalid();
        string? previousId = null;
        for (var start = 0; start < members.Count;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = new ResultMemberReference[Math.Min(BatchSize, members.Count - start)];
            for (var index = 0; index < batch.Length; index++)
            {
                var member = members[start + index];
                ValidateMember(member, copy.Boundary);
                if (previousId is not null && StringComparer.Ordinal.Compare(previousId, member.ItemId) >= 0) throw Invalid();
                previousId = member.ItemId;
                batch[index] = member;
            }
            fingerprint = AppendFingerprint(fingerprint, start, batch);
            start += batch.Length;
        }
        return fingerprint;
    }

    public static void ValidateMember(ResultMemberReference member, long boundary)
    {
        if (member is null || member.Sequence < 1 || member.Sequence > boundary) throw Invalid();
        ValidateIdentity(member.ItemId);
    }

    public static void ValidateFingerprint(string fingerprint)
    {
        if (fingerprint is null || fingerprint.Length != 64 || fingerprint.Any(ch => ch is not (>= '0' and <= '9') and not (>= 'A' and <= 'F')))
            throw Invalid();
    }

    private static void ValidateIdentity(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.IndexOf('\0') >= 0 || !PreviewLayoutContract.WellFormed(value)) throw Invalid();
    }
    private static string Extension(string value)
    {
        if (value is null || !PreviewLayoutContract.WellFormed(value)) throw Invalid();
        var extension = value.Trim();
        if (extension.StartsWith("*.", StringComparison.Ordinal)) extension = extension[1..];
        if (extension.Length > 64 || extension.IndexOfAny(['*', '?', '/', '\\', ':']) >= 0) throw Invalid();
        return extension.Length == 0 || extension == "." ? "" : (extension.StartsWith('.') ? extension : "." + extension).ToLowerInvariant();
    }
    private static string Folder(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 32768 || !PreviewLayoutContract.WellFormed(value) || !Path.IsPathFullyQualified(value) ||
            value.StartsWith(@"\\", StringComparison.Ordinal)) throw Invalid();
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
    }
    private static ArgumentException Invalid() => new("结果范围无效或不完整，请重新选择。");
}
