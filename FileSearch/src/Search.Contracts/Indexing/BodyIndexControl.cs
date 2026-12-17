using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

public enum BodyIndexOperationKind { Refresh, Select, Create, Update, Rebuild, Reconcile, ImportSnapshot, SelectMany, Renew }
public enum BodyIndexReceiptState { Unknown, Uncommitted, Committed }
public sealed record BodyIndexBuildReceipt(string CommandId, string IndexId, BodyIndexReceiptState State);
public enum BodyIndexOperationStatus { Running, Cancelling, Completed, Cancelled, Failed, NeedsReconcile }

public sealed record BodyIndexProgress(int Sources, int CompleteBodies, int NameOnly, int Uncovered, long AccountedBytes);
public sealed record BodyIndexEntryView(string Id, string? Name, string? GenerationId, DateTimeOffset? UpdatedUtc,
    int? Sources, int? CompleteBodies, int? NameOnly, int? Uncovered, int? RetainedCommits, int? OrphanedFiles,
    long? StoredBytes, long? CapacityBytes, DateTimeOffset CheckedUtc, string? Notice);
public sealed record BodyIndexOperationView(string CommandId, string? IndexId, BodyIndexOperationKind Kind,
    BodyIndexOperationStatus Status, DateTimeOffset StartedUtc, DateTimeOffset? FinishedUtc,
    BodyIndexProgress? Progress, string? GenerationId, string? Notice, bool ResourcesSettled = false);
public sealed record BodyIndexStatus(bool Enabled, string? SelectedIndexId, BodyIndexEntryView[] Indexes,
    BodyIndexOperationView? Operation, bool Closing, string? Notice, bool Available = true, string[]? SelectedIndexIds = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BodyIndexBuildCommand
{
    [JsonRequired] public string CommandId { get; init; } = "";
    [JsonRequired] public BodyIndexOperationKind Kind { get; init; }
    [JsonRequired] public BodyIndexDefinition Definition { get; init; } = new();
    [JsonRequired] public string? ExpectedGenerationId { get; init; }
    [JsonRequired] public bool SelectOnComplete { get; init; }
}

public static class BodyIndexControlContract
{
    public static BodyIndexBuildCommand Copy(BodyIndexBuildCommand value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!BodyIndexDefinitionContract.Id(value.CommandId) ||
            value.Kind is not (BodyIndexOperationKind.Create or BodyIndexOperationKind.Update or BodyIndexOperationKind.Rebuild) ||
            value.Kind == BodyIndexOperationKind.Create && value.ExpectedGenerationId is not null ||
            value.Kind != BodyIndexOperationKind.Create && !BodyIndexDefinitionContract.Id(value.ExpectedGenerationId!))
            throw new ArgumentException("索引构建命令或预期代次无效。");
        return value with { Definition = BodyIndexDefinitionContract.Copy(value.Definition) };
    }

    public static BodyIndexBuildCommand ReadBuild(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("索引构建命令无效。");
        string[] expected = ["commandId", "kind", "definition", "expectedGenerationId", "selectOnComplete"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!expected.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw new ArgumentException("索引构建命令包含未知或重复字段。");
        if (seen.Count != expected.Length) throw new ArgumentException("索引构建命令缺少必要字段。");
        var definition = BodyIndexDefinitionContract.Read(value.GetProperty("definition"));
        var command = value.Deserialize<BodyIndexBuildCommand>(Protocol.Json) ?? throw new ArgumentException("索引构建命令无效。");
        return Copy(command with { Definition = definition });
    }
}
