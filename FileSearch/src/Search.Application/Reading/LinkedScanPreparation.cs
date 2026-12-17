using Search.Contracts;

namespace Search.Application;

/// <summary>A frozen in-memory pair, deliberately not a legacy ScanRequest payload or execution approval.</summary>
public sealed class LinkedScanPreparation
{
    private readonly ScanRequest request;
    private readonly LinkedScanSelection selection;
    private LinkedScanPreparation(ScanRequest request, LinkedScanSelection selection)
    { this.request = request; this.selection = selection; }

    public static LinkedScanPreparation Freeze(ScanRequest request, LinkedScanSelection selection)
    {
        var intent = LinkedScanSelectionContract.Copy(selection);
        LinkedScanSelectionContract.ValidateRequest(request, intent);
        var frozen = RequestSnapshot.PrepareTemplate(request with { LinkedScan = intent });
        LinkedScanSelectionContract.ValidateRequest(frozen, intent);
        return new(frozen, intent);
    }

    public ScanRequest CopyRequest() => RequestSnapshot.Copy(request);
    public LinkedScanSelection CopySelection() => LinkedScanSelectionContract.Copy(selection);

    public void RequireAvailable()
    {
        if (!LinkedScanSelectionContract.Available)
            throw new NotSupportedException("链接扫描的发现、授权和持久入口尚未闭合及统一验收，不能启动。");
    }
}
