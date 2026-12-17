using Search.Contracts;

namespace Search.Application;

public static class LinkedContentResult
{
    public static ResultItem Bind(ResultItem item, ContentReadSession session, ScanRequest request)
    {
        if (session is not ILinkedContentReadSession linked)
        {
            if (item.LinkedSource is not null) throw new InvalidDataException("普通读取会话不能保留链接来源证明。");
            return item;
        }
        LinkedScanSelectionContract.ValidateScope(request);
        if (linked.LinkedMetadata is not { } metadata) throw new InvalidDataException("链接扫描缺少固定句柄元数据。");
        metadata.Validate();
        if (item.Size != metadata.Size || item.Modified != metadata.ModifiedUtc ||
            item.CreatedUtc != metadata.CreatedUtc || item.AccessedUtc != metadata.AccessedUtc)
            throw new InvalidDataException("扫描结果元数据不是同一链接读取会话的固定观察。");
        if (request.LinkedScan is not { } intent || !intent.ScopeRoots.Contains(linked.LinkedSource.ScopePath, StringComparer.Ordinal) ||
            session.Protected || session.SupportsDeferredText || session.SourceChangedDuringRead || item.ChangedDuringRead ||
            session.Coverage != ReadCoverage.Complete || session.Provider != "text" ||
            session.SourceHash != linked.LinkedSource.SourceSha256 || item.LinkedSource is not null)
            throw new InvalidDataException("链接读取身份与冻结请求或结果状态不一致。");
        var result = item with { LinkedSource = linked.LinkedSource };
        LinkedFileSourceContract.ValidateResult(result);
        return result;
    }
}
