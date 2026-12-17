using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public async Task<byte[]> EncodeScanConditionsAsync(ScanRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ScanPathTextContract.ValidateRequest(request);
        var bytes = await CallAsync<byte[]>("encodeScanConditions", request, token).ConfigureAwait(false);
        if (bytes.Length is 0 or > SavedScanConditionsContract.MaximumBytes)
            throw new InvalidDataException("保存的查找条件无法确认，请重试。");
        return bytes;
    }

    public async Task<ScanRequest> DecodeScanConditionsAsync(byte[] bytes, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is 0 or > SavedScanConditionsContract.MaximumBytes)
            throw new ArgumentException("查找条件文件为空或过大。", nameof(bytes));
        var request = await CallAsync<ScanRequest>("decodeScanConditions", bytes, token).ConfigureAwait(false);
        ScanPathTextContract.ValidateRequest(request);
        if (request.ResultScope is not null || request.IsRuleTrial)
            throw new InvalidDataException("载入的查找条件无法确认，请重试。");
        return request;
    }
}
