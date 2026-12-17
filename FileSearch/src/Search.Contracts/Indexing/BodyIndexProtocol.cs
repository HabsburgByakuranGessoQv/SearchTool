using System.Text.Json;

namespace Search.Contracts;

public sealed record BodyIndexCommandKey(string CommandId);
public sealed record BodyIndexTargetCommand(string CommandId, string IndexId);
public sealed record BodyIndexTarget(string IndexId);
public sealed record BodyIndexCommandLookup(string CommandId, BodyIndexOperationView? Operation);

public static class BodyIndexProtocol
{
    public static bool IsCommand(string command) => command is "bodyIndexState" or "bodyIndexBuild" or "bodyIndexRefresh" or
        "bodyIndexSelect" or "bodyIndexSelectMany" or "bodyIndexRenew" or "bodyIndexReconcile" or "bodyIndexDisable" or "bodyIndexCancel" or "bodyIndexCommand" or "bodyIndexQuery" or "bodyIndexDefinition" or "bodyIndexBuildReceipt" or "bodyIndexRenewalReceipt" || BodyIndexSnapshotProtocol.IsCommand(command);
    public static bool StartsOperation(string command) => command is "bodyIndexBuild" or "bodyIndexRefresh" or
        "bodyIndexSelect" or "bodyIndexSelectMany" or "bodyIndexRenew" or "bodyIndexReconcile";

    public static bool Mentions(JsonElement envelope) => envelope.ValueKind == JsonValueKind.Object &&
        envelope.EnumerateObject().Any(property => property.Name.Equals("command", StringComparison.OrdinalIgnoreCase) &&
            property.Value.ValueKind == JsonValueKind.String && IsCommand(property.Value.GetString()!));

    public static RpcRequest ReadRequest(JsonElement envelope)
    {
        Fields(envelope, "command", "requestId", "payload", "protocolVersion");
        var request = envelope.Deserialize<RpcRequest>(Protocol.Json) ?? throw Invalid();
        if (!IsCommand(request.Command) || request.RequestId is not { Length: > 0 and <= 128 } ||
            request.ProtocolVersion != Protocol.Version) throw Invalid();
        return request;
    }
    public static void Empty(JsonElement payload) => Fields(payload);
    public static string CommandId(JsonElement payload)
    {
        Fields(payload, "commandId"); return Id(payload, "commandId");
    }
    public static string IndexId(JsonElement payload)
    {
        Fields(payload, "indexId"); return Id(payload, "indexId");
    }
    public static BodyIndexTargetCommand TargetCommand(JsonElement payload)
    {
        Fields(payload, "commandId", "indexId");
        return new(Id(payload, "commandId"), Id(payload, "indexId"));
    }
    public static void Validate(BodyIndexOperationView value)
    {
        if (value is null || !BodyIndexDefinitionContract.Id(value.CommandId) ||
            value.IndexId is not null && !BodyIndexDefinitionContract.Id(value.IndexId) ||
            !Enum.IsDefined(value.Kind) || !Enum.IsDefined(value.Status) ||
            (value.Kind is BodyIndexOperationKind.Refresh or BodyIndexOperationKind.SelectMany) != (value.IndexId is null) ||
            !Time(value.StartedUtc) || value.FinishedUtc is { } end && (!Time(end)) ||
            value.GenerationId is not null && !BodyIndexDefinitionContract.Id(value.GenerationId) ||
            !Text(value.Notice, 2048) ||
            (value.Status is BodyIndexOperationStatus.Running or BodyIndexOperationStatus.Cancelling
                ? InvalidActive(value) : InvalidTerminal(value))) throw Invalid();
        if (value.Progress is { } p && (p.Sources < 0 || p.Sources > 100000 || p.CompleteBodies < 0 ||
            p.NameOnly < 0 || p.Uncovered < 0 || (long)p.CompleteBodies + p.NameOnly + p.Uncovered != p.Sources ||
            p.AccountedBytes is < 0 or > 128L * 1024 * 1024)) throw Invalid();
    }
    private static bool InvalidActive(BodyIndexOperationView value) => value.ResourcesSettled || value.FinishedUtc is not null;
    private static bool InvalidTerminal(BodyIndexOperationView value) => value.FinishedUtc is null;

    public static void Validate(BodyIndexStatus state)
    {
        if (state is null || state.Indexes is null || state.Indexes.Length > 32 ||
            state.SelectedIndexId is not null && !BodyIndexDefinitionContract.Id(state.SelectedIndexId) ||
            state.Enabled && (!state.Available || state.Closing || state.SelectedIndexId is null) || !Text(state.Notice, 2048)) throw Invalid();
        var selected = BodyIndexSelectionContract.SelectedIds(state);
        if (selected.Length > BodyIndexSelectionContract.MaximumIndexes ||
            selected.Any(id => !BodyIndexDefinitionContract.Id(id)) ||
            selected.Distinct(StringComparer.Ordinal).Count() != selected.Length ||
            state.SelectedIndexId != selected.FirstOrDefault() || state.Enabled != (selected.Length > 0)) throw Invalid();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in state.Indexes)
        {
            if (entry is null || !BodyIndexDefinitionContract.Id(entry.Id) || !ids.Add(entry.Id) ||
                !Text(entry.Name, 160) || !Text(entry.Notice, 2048) || !Time(entry.CheckedUtc) ||
                entry.GenerationId is not null && !BodyIndexDefinitionContract.Id(entry.GenerationId) ||
                entry.UpdatedUtc is { } time && !Time(time) || entry.Sources is < 0 or > 100000 ||
                entry.CompleteBodies is < 0 || entry.NameOnly is < 0 || entry.Uncovered is < 0 ||
                entry.RetainedCommits is < 0 or > 128 || entry.OrphanedFiles is < 0 or > 260 ||
                entry.StoredBytes is < 0 or > 512L * 1024 * 1024 || entry.CapacityBytes is < 1 or > 512L * 1024 * 1024)
                throw Invalid();
            if (entry.GenerationId is not null && (entry.UpdatedUtc is null || entry.Sources is null ||
                entry.CompleteBodies is null || entry.NameOnly is null || entry.Uncovered is null ||
                (long)entry.CompleteBodies.Value + entry.NameOnly.Value + entry.Uncovered.Value != entry.Sources))
                throw Invalid();
        }
        if (selected.Any(id => !state.Indexes.Any(item => item.Id == id && item.GenerationId is not null))) throw Invalid();
        if (state.Operation is not null) Validate(state.Operation);
    }

    private static string Id(JsonElement payload, string name)
    {
        var field = payload.GetProperty(name);
        var value = field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        return value is not null && BodyIndexDefinitionContract.Id(value) ? value : throw Invalid();
    }
    private static void Fields(JsonElement value, params string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!expected.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name)) throw Invalid();
        if (seen.Count != expected.Length) throw Invalid();
    }
    private static bool Time(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;
    private static bool Text(string? value, int maximum) => value is null || value.Length <= maximum && PreviewLayoutContract.WellFormed(value);
    private static ArgumentException Invalid() => new("正文索引操作或状态无法确认。");
}

