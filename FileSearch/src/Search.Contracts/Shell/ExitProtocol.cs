using System.Text.Json;

namespace Search.Contracts;

public readonly record struct ExitSnapshot(Guid InstanceId, long Generation, bool HasWork);
public enum ExitState { WorkChanged, CommittedPending, CleanupFailed, Completed, StateUnknown, WrongInstance }
public readonly record struct ExitStatus(Guid InstanceId, ExitState State, long Attempt);
public readonly record struct ContinueExitCommand(Guid InstanceId, long ExpectedAttempt);

// Strict validation is limited to exit messages; existing application contracts retain their semantics.
public static class ExitProtocol
{
    public static bool IsExitCommand(string? command) => command is "inspectExit" or "commitExit" or "observeExit" or "continueExit";

    public static bool MentionsExit(JsonElement envelope)
    {
        if (envelope.ValueKind != JsonValueKind.Object) return false;
        foreach (var item in envelope.EnumerateObject())
            if (item.Name.Equals("command", StringComparison.OrdinalIgnoreCase) && item.Value.ValueKind == JsonValueKind.String &&
                IsExitCommand(item.Value.GetString())) return true;
        return false;
    }

    public static void ValidateEnvelope(JsonElement envelope)
    {
        RequireFields(envelope, "command", "requestId", "payload", "protocolVersion");
        var command = envelope.GetProperty("command");
        var requestId = envelope.GetProperty("requestId");
        var version = envelope.GetProperty("protocolVersion");
        if (command.ValueKind != JsonValueKind.String || !IsExitCommand(command.GetString()) ||
            requestId.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(requestId.GetString()) || requestId.GetString()!.Length > 128 ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var value) || value != Protocol.Version)
            throw new ArgumentException("退出请求无法确认。");
        var payload = envelope.GetProperty("payload");
        switch (command.GetString())
        {
            case "inspectExit": RequireFields(payload); break;
            case "commitExit": _ = ReadSnapshot(payload); break;
            case "observeExit": _ = ReadInstance(payload); break;
            case "continueExit": _ = ReadContinue(payload); break;
        }
    }

    public static ExitSnapshot ReadSnapshot(JsonElement payload)
    {
        RequireFields(payload, "instanceId", "generation", "hasWork");
        var instance = GuidValue(payload.GetProperty("instanceId"));
        var generation = payload.GetProperty("generation");
        var work = payload.GetProperty("hasWork");
        if (generation.ValueKind != JsonValueKind.Number || !generation.TryGetInt64(out var value) || value < 0 ||
            work.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException("退出检查结果无效。");
        return new(instance, value, work.GetBoolean());
    }

    public static Guid ReadInstance(JsonElement payload)
    {
        RequireFields(payload, "instanceId");
        return GuidValue(payload.GetProperty("instanceId"));
    }

    public static ContinueExitCommand ReadContinue(JsonElement payload)
    {
        RequireFields(payload, "instanceId", "expectedAttempt");
        var instance = GuidValue(payload.GetProperty("instanceId"));
        var attempt = payload.GetProperty("expectedAttempt");
        if (attempt.ValueKind != JsonValueKind.Number || !attempt.TryGetInt64(out var value) || value < 1)
            throw new ArgumentException("退出重试状态无效。");
        return new(instance, value);
    }

    public static ExitSnapshot ReadSnapshotResponse(JsonElement envelope, string requestId) =>
        ReadSnapshot(ReadSuccessPayload(envelope, requestId));

    public static ExitStatus ReadStatusResponse(JsonElement envelope, string requestId, Guid expectedInstance, bool allowWorkChanged)
    {
        if (expectedInstance == Guid.Empty) throw new ArgumentException("后台身份无法确认。");
        var payload = ReadSuccessPayload(envelope, requestId);
        RequireFields(payload, "instanceId", "state", "attempt");
        var instance = GuidValue(payload.GetProperty("instanceId"));
        var stateValue = payload.GetProperty("state");
        var attemptValue = payload.GetProperty("attempt");
        if (stateValue.ValueKind != JsonValueKind.String || stateValue.GetString() is not { } text ||
            !Enum.TryParse<ExitState>(text, false, out var state) || !Enum.IsDefined(state) || text != state.ToString() ||
            attemptValue.ValueKind != JsonValueKind.Number || !attemptValue.TryGetInt64(out var attempt) || attempt < 0 ||
            state is ExitState.CommittedPending or ExitState.CleanupFailed or ExitState.Completed && attempt == 0 ||
            state == ExitState.WorkChanged && attempt != 0 ||
            state == ExitState.WorkChanged && !allowWorkChanged ||
            instance != expectedInstance && state != ExitState.WrongInstance ||
            instance == expectedInstance && state == ExitState.WrongInstance)
            throw new ArgumentException("后台退出状态无法确认。");
        return new(instance, state, attempt);
    }

    private static JsonElement ReadSuccessPayload(JsonElement envelope, string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 128)
            throw new ArgumentException("操作信息无法确认。");
        RequireFields(envelope, "requestId", "ok", "payload", "errorCode", "error");
        var id = envelope.GetProperty("requestId");
        if (id.ValueKind != JsonValueKind.String || id.GetString() != requestId ||
            envelope.GetProperty("ok").ValueKind != JsonValueKind.True ||
            envelope.GetProperty("errorCode").ValueKind != JsonValueKind.Null ||
            envelope.GetProperty("error").ValueKind != JsonValueKind.Null)
            throw new ArgumentException("后台退出回复无法确认。");
        return envelope.GetProperty("payload");
    }
    private static Guid GuidValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text ||
            !Guid.TryParseExact(text, "D", out var id) || id == Guid.Empty || text != id.ToString("D"))
            throw new ArgumentException("后台身份无法确认。");
        return id;
    }

    private static void RequireFields(JsonElement value, params string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("退出请求无法确认。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in value.EnumerateObject())
        {
            if (!fields.Contains(field.Name, StringComparer.Ordinal) || !seen.Add(field.Name))
                throw new ArgumentException("退出请求包含无法确认的内容。");
        }
        if (seen.Count != fields.Length) throw new ArgumentException("退出请求不完整。");
    }
}


