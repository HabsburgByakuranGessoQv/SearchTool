using System.Threading.Channels;
using ModelContextProtocol.Protocol;

namespace Search.Mcp;

// A request ID is accepted at most once per connection, so another response cannot
// acknowledge the wrong admitted output. Reconnect after the bounded ID budget.
internal sealed class McpDeliveryTransport(ITransport inner, Action? failConnection = null,
    CancellationToken deliveryLifetime = default) : ITransport
{
    private readonly object gate = new();
    private readonly Dictionary<RequestId, Entry> entries = [];
    private readonly HashSet<RequestId> received = [];
    private readonly HashSet<RequestId> responded = [];
    private ChannelReader<JsonRpcMessage>? guardedReader;
    private bool disposed;
    private bool faulted;
    private const int MaxTrackedIds = 4096;

    internal void Register(RequestId id, Func<CancellationToken, Task> confirm)
    {
        ArgumentNullException.ThrowIfNull(confirm);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (faulted) throw new IOException("AI 连接已中断。");
            if (responded.Contains(id) || entries.Count >= MaxTrackedIds || !entries.TryAdd(id, new(confirm)))
                throw new InvalidOperationException("AI 响应标识无法确认。");
        }
    }

    public string? SessionId => inner.SessionId;
    public ChannelReader<JsonRpcMessage> MessageReader
    {
        get { lock (gate) return guardedReader ??= new GuardedReader(inner.MessageReader, this); }
    }

    private void ObserveRequest(RequestId id)
    {
        bool refused;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            refused = faulted || received.Count >= MaxTrackedIds || !received.Add(id);
            if (refused) faulted = true;
        }
        if (!refused) return;
        failConnection?.Invoke();
        throw new IOException("AI 请求标识重复或数量已达上限。");
    }

    public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
    {
        var id = message switch
        {
            JsonRpcResponse response => (RequestId?)response.Id,
            JsonRpcError error => error.Id,
            _ => null
        };
        Entry? entry = null;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (faulted) throw new IOException("AI 连接已中断。");
            if (id is { } responseId && (responded.Count >= MaxTrackedIds || !responded.Add(responseId)))
                throw new IOException("AI 响应标识已使用。");
            if (id is { } value && entries.TryGetValue(value, out entry))
            {
                if (entry.Started) throw new IOException("AI 响应标识已使用。");
                entry.Started = true;
            }
        }
        // An admitted response may already be visible to the reader when the request is cancelled.
        // Keep its write and confirmation on the bounded connection lifetime.
        var sendToken = entry is null ? cancellationToken : deliveryLifetime;
        await inner.SendMessageAsync(message, sendToken).ConfigureAwait(false);
        // A failed or interrupted write must never be acknowledged as finished.
        if (entry is not null) await entry.Confirm(sendToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        // Pending entries are intentionally not confirmed on disposal.
        await inner.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class Entry(Func<CancellationToken, Task> confirm)
    {
        internal bool Started;
        internal Func<CancellationToken, Task> Confirm { get; } = confirm;
    }

    private sealed class GuardedReader(ChannelReader<JsonRpcMessage> inner, McpDeliveryTransport owner) : ChannelReader<JsonRpcMessage>
    {
        public override Task Completion => inner.Completion;
        public override ValueTask<bool> WaitToReadAsync(CancellationToken token = default) => inner.WaitToReadAsync(token);
        public override bool TryRead(out JsonRpcMessage item)
        {
            if (!inner.TryRead(out item!)) return false;
            if (item is JsonRpcRequest request) owner.ObserveRequest(request.Id);
            return true;
        }
    }
}
