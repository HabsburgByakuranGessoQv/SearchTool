using System.Text.Json.Serialization;

namespace Search.Contracts;

public enum StartReceiptState { Unknown, Preparing, Cancelling, Accepted, Cancelled }
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StartCommandKey([property: JsonRequired] string CommandId);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StartReceipt([property: JsonRequired] string CommandId,
    [property: JsonRequired] StartReceiptState State, string? JobId = null);

public static class StartControlContract
{
    public static void ValidateKey(string commandId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        if (commandId.Length > 128) throw new ArgumentException("操作标识过长。", nameof(commandId));
    }

    public static StartReceipt Validate(StartReceipt value, string commandId)
    {
        ArgumentNullException.ThrowIfNull(value);
        ValidateKey(commandId);
        if (value.CommandId != commandId || !Enum.IsDefined(value.State) ||
            (value.State == StartReceiptState.Accepted
                ? string.IsNullOrWhiteSpace(value.JobId) || value.JobId.Length > 256
                : value.JobId is not null)) throw new ArgumentException("准备状态无效，请重试。");
        return value;
    }
}
