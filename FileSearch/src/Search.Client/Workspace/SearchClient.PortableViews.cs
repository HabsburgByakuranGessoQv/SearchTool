using System.Text.Json;
using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public async Task<PortableWorkspaceView> OpenPortableViewAsync(PortableViewOpen request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        PortableWorkspaceProtocol.SavedId(request.ViewId);
        PortableWorkspaceProtocol.Validate(request.Selection);
        JsonElement raw;
        try { raw = await PortableCallAsync("portableViewOpen", request, token).ConfigureAwait(false); }
        catch (SearchServiceException error) when (request.IncludeSearchCaptions &&
            error is { Code: "OperationFailed", Message: "会话交接信息无法识别。" })
        {
            // An older host rejects the extra request field before creating the view.
            raw = await PortableCallAsync("portableViewOpen", request with { IncludeSearchCaptions = false }, token).ConfigureAwait(false);
        }
        var view = PortableWorkspaceProtocol.Read<PortableWorkspaceView>(raw);
        PortableViewContract.Validate(view, request.Selection.Id);
        if (view.ViewId != request.ViewId) throw new InvalidDataException("返回的只读会话与本次打开操作不一致。");
        return view;
    }

    public async Task<bool> ClosePortableViewAsync(string viewId, CancellationToken token = default)
    {
        PortableWorkspaceProtocol.SavedId(viewId);
        var raw = await PortableCallAsync("portableViewClose", new PortableViewClose(viewId), token).ConfigureAwait(false);
        var result = PortableWorkspaceProtocol.Read<PortableViewClosed>(raw);
        if (result.ViewId != viewId) throw new InvalidDataException("只读会话关闭响应不一致。");
        return result.Closed;
    }

    public async Task<PortableWorkspaceSession> ReadPortableSessionAsync(PortableViewSession request, CancellationToken token = default)
    {
        PortableViewContract.Validate(request);
        using var content = await ReadPortableBufferAsync("portableViewSession", request,
            PortableWorkspaceContract.MaximumRecordBytes, token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(content.GetBuffer().AsMemory(0, checked((int)content.Length)));
        var record = PortableWorkspaceProtocol.Read<PortableWorkspaceRecord>(document.RootElement);
        if (record.Kind != "session" || record.Session is not { } session || record.Header is not null ||
            record.Result is not null || record.Seal is not null || session.Job?.Id != request.JobId)
            throw new InvalidDataException("只读会话内容与本次选择不一致。");
        // The host already validated the package header before exposing this view.
        PortableWorkspaceContract.ValidateSession(session, PortableWorkspaceContract.Format);
        return session;
    }

    public async Task<PortableViewPage> ReadPortableViewPageAsync(PortableViewPageRequest request, long boundary,
        CancellationToken token = default)
    {
        PortableViewContract.Validate(request);
        using var content = await ReadPortableBufferAsync("portableViewPage", request,
            PortableViewContract.MaximumPageBytes, token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(content.GetBuffer().AsMemory(0, checked((int)content.Length)));
        var page = PortableWorkspaceProtocol.Read<PortableViewPage>(document.RootElement);
        PortableViewContract.Validate(page, request, boundary);
        return page;
    }

    private async Task<MemoryStream> ReadPortableBufferAsync(string command, object request, long maximum, CancellationToken token)
    {
        var buffer = new MemoryStream();
        try
        {
            await CopyFramedTransferAsync(command, request, buffer, maximum, token).ConfigureAwait(false);
            return buffer;
        }
        catch { buffer.Dispose(); throw; }
    }
}
