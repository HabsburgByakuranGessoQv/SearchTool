using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Contracts;

public static class ResultAnnotationProtocol
{
    private static readonly JsonSerializerOptions Json = CreateJson();
    private static JsonSerializerOptions CreateJson()
    {
        var options = new JsonSerializerOptions(Protocol.Json) { PropertyNameCaseInsensitive = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, NumberHandling = JsonNumberHandling.Strict };
        options.Converters.Clear(); options.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
        return options;
    }

    public static bool IsCommand(string command) => command is "resultAnnotationsRead" or "resultAnnotationsApply" or
        "resultAnnotationsUndo" or "resultAnnotationsReceipt";
    public static bool IsMutation(string command) => command is "resultAnnotationsApply" or "resultAnnotationsUndo";
    public static bool Mentions(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Any(property => property.Name.Equals("command", StringComparison.OrdinalIgnoreCase) &&
            property.Value.ValueKind == JsonValueKind.String && IsCommand(property.Value.GetString()!));

    public static RpcRequest ReadRequest(JsonElement value)
    {
        Fields(value, ["command", "requestId", "payload", "protocolVersion"]);
        var request = Decode<RpcRequest>(value);
        if (!IsCommand(request.Command) || request.ProtocolVersion != Protocol.Version ||
            request.RequestId is not { Length: > 0 and <= 128 } || string.IsNullOrWhiteSpace(request.RequestId) ||
            !PreviewLayoutContract.WellFormed(request.RequestId) || request.RequestId.Any(char.IsControl)) throw Invalid();
        return request;
    }

    public static RpcResponse ReadResponse(JsonElement value, string requestId)
    {
        Fields(value, ["requestId", "ok", "payload", "errorCode", "error"], ["waitingForReadBudget", "readingProgress"]);
        var response = Decode<RpcResponse>(value);
        if (response.RequestId != requestId || response.WaitingForReadBudget || response.ReadingProgress ||
            (response.Ok ? response.ErrorCode is not null || response.Error is not null :
                response.Payload.ValueKind != JsonValueKind.False || response.ErrorCode is not { Length: > 0 and <= 64 } ||
                response.Error is not { Length: > 0 and <= 1024 } || !PreviewLayoutContract.WellFormed(response.Error))) throw Invalid();
        return response;
    }

    public static ResultAnnotationReadRequest ReadSelection(JsonElement value)
    {
        Fields(value, ["items"], ["boundary"]);
        foreach (var item in Items(value, ResultAnnotationContract.MaximumReadItems)) Key(item);
        return ResultAnnotationContract.Copy(Decode<ResultAnnotationReadRequest>(value));
    }

    public static ResultAnnotationMutationRequest ReadMutation(JsonElement value)
    {
        Fields(value, ["commandId", "items"]);
        foreach (var item in Items(value, ResultAnnotationContract.MaximumMutationItems))
        {
            Fields(item, ["key", "sourceIdentity", "expectedRevision", "mark", "note"]);
            Key(item.GetProperty("key")); Mark(item.GetProperty("mark"));
        }
        return ResultAnnotationContract.Copy(Decode<ResultAnnotationMutationRequest>(value));
    }

    public static ResultAnnotationUndoRequest ReadUndo(JsonElement value)
    {
        Fields(value, ["commandId", "originalCommandId"]);
        return ResultAnnotationContract.Copy(Decode<ResultAnnotationUndoRequest>(value));
    }

    public static Guid ReadReceiptRequest(JsonElement value)
    {
        Fields(value, ["commandId"]);
        var request = Decode<ResultAnnotationReceiptRequest>(value);
        if (request.CommandId == Guid.Empty) throw Invalid();
        return request.CommandId;
    }

    public static ResultAnnotationReadResponse ReadEntries(JsonElement value, ResultAnnotationReadRequest request)
    {
        Fields(value, ["items", "boundary"]);
        foreach (var item in Items(value, ResultAnnotationContract.MaximumReadItems))
        {
            Fields(item, ["key", "sourceIdentity", "sourceHash", "annotation"]); Key(item.GetProperty("key"));
            var annotation = item.GetProperty("annotation");
            if (annotation.ValueKind != JsonValueKind.Null)
            {
                Fields(annotation, ["key", "sourceIdentity", "revision", "mark", "note", "updatedAt", "sourceHash"]);
                Key(annotation.GetProperty("key")); Mark(annotation.GetProperty("mark"));
            }
        }
        return ResultAnnotationContract.Copy(Decode<ResultAnnotationReadResponse>(value), request);
    }

    public static ResultAnnotationReceipt ReadReceipt(JsonElement value)
    {
        Fields(value, ["commandId", "requestHash", "appliedAt", "items", "undoOf"]);
        foreach (var item in Items(value, ResultAnnotationContract.MaximumMutationItems))
        {
            Fields(item, ["key", "sourceIdentity", "revision"]); Key(item.GetProperty("key"));
        }
        return ResultAnnotationContract.Copy(Decode<ResultAnnotationReceipt>(value));
    }

    public static ResultAnnotationReceipt? ReadLookup(JsonElement value, Guid commandId)
    {
        Fields(value, ["commandId", "receipt"]);
        var field = value.GetProperty("commandId");
        if (field.ValueKind != JsonValueKind.String || !field.TryGetGuid(out var actual) || actual != commandId || actual == Guid.Empty) throw Invalid();
        var payload = value.GetProperty("receipt");
        if (payload.ValueKind == JsonValueKind.Null) return null; // Absence is not proof that an earlier RPC has drained.
        var receipt = ReadReceipt(payload);
        if (receipt.CommandId != commandId) throw Invalid();
        return receipt;
    }

    public static ResultAnnotationReceipt ValidateApplied(ResultAnnotationReceipt receipt, ResultAnnotationMutationRequest request)
    {
        receipt = ResultAnnotationContract.Copy(receipt); request = ResultAnnotationContract.Copy(request);
        if (receipt.CommandId != request.CommandId || receipt.RequestHash != ResultAnnotationContract.RequestHash(request) ||
            receipt.UndoOf is not null || receipt.Items.Length != request.Items.Length) throw Invalid();
        for (var index = 0; index < receipt.Items.Length; index++)
        {
            var item = receipt.Items[index]; var expected = request.Items[index];
            if (item.Key != expected.Key || item.SourceIdentity != expected.SourceIdentity || item.Revision != expected.ExpectedRevision + 1) throw Invalid();
        }
        return receipt;
    }

    public static ResultAnnotationReceipt ValidateUndone(ResultAnnotationReceipt receipt, ResultAnnotationUndoRequest request)
    {
        receipt = ResultAnnotationContract.Copy(receipt); request = ResultAnnotationContract.Copy(request);
        if (receipt.CommandId != request.CommandId || receipt.RequestHash != ResultAnnotationContract.RequestHash(request) ||
            receipt.UndoOf != request.OriginalCommandId) throw Invalid();
        return receipt;
    }

    public static ResultAnnotationReceipt ValidateUndone(ResultAnnotationReceipt receipt, ResultAnnotationUndoRequest request,
        ResultAnnotationReceipt original)
    {
        receipt = ValidateUndone(receipt, request); original = ResultAnnotationContract.Copy(original);
        if (original.CommandId != request.OriginalCommandId || original.UndoOf is not null || receipt.Items.Length != original.Items.Length) throw Invalid();
        for (var index = 0; index < receipt.Items.Length; index++)
        {
            var item = receipt.Items[index]; var prior = original.Items[index];
            if (prior.Revision == long.MaxValue || item.Key != prior.Key || item.SourceIdentity != prior.SourceIdentity ||
                item.Revision != prior.Revision + 1) throw Invalid();
        }
        return receipt;
    }

    private static void Key(JsonElement value) => Fields(value, ["jobId", "itemId", "sequence"]);
    private static void Mark(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not ("None" or "Todo" or "Reviewed" or "Irrelevant")) throw Invalid();
    }
    private static JsonElement.ArrayEnumerator Items(JsonElement value, int maximum)
    {
        var items = value.GetProperty("items");
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() is < 1 || items.GetArrayLength() > maximum) throw Invalid();
        return items.EnumerateArray();
    }
    private static T Decode<T>(JsonElement value)
    {
        try { return value.Deserialize<T>(Json) ?? throw Invalid(); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        { throw new ArgumentException("结果标记交接内容无法识别。", error); }
    }
    private static void Fields(JsonElement value, string[] required, string[]? optional = null)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!seen.Add(property.Name) || !required.Contains(property.Name, StringComparer.Ordinal) &&
                !(optional?.Contains(property.Name, StringComparer.Ordinal) ?? false)) throw Invalid();
        if (required.Any(field => !seen.Contains(field))) throw Invalid();
    }
    private static ArgumentException Invalid() => new("结果标记交接身份、字段或回执无法确认。");
}

