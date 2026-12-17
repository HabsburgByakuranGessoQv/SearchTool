using Search.Application;
using Search.Contracts;
using SharedLeaseDraft;

namespace Search.Infrastructure.Discovery;

/// <summary>Current authority must be supplied separately; no construction from saved identity.</summary>
internal static class ReparseResultReopen
{
    internal static Task<ContentReadSession> OpenAsync(ReparseTaskScope currentAuthority, SharedReaderLease assets,
        ScanRequest frozenRequest, ResultItem item, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(currentAuthority); ArgumentNullException.ThrowIfNull(assets);
        token.ThrowIfCancellationRequested();
        LinkedFileSourceContract.ValidateResult(item);
        var source = item.LinkedSource ?? throw new ArgumentException("记录没有独立链接来源。");
        LinkedScanSelectionContract.ValidateScope(frozenRequest);
        var intent = frozenRequest.LinkedScan is { } selected ? LinkedScanSelectionContract.Copy(selected)
            : throw new NotSupportedException("旧记录缺少冻结链接意图，不能自动授予当前访问权限。");
        if (!intent.ScopeRoots.Contains(source.ScopePath, StringComparer.Ordinal) || source.SourceBytes > intent.MaximumBufferedBytes)
            throw new InvalidDataException("保存来源超出冻结范围或有界重开容量。");
        currentAuthority.ValidateIntent(intent);
        var options = new TextReadOptions(frozenRequest.TextEncoding, frozenRequest.TextLineEndings);
        var reads = source.SourceBytes == 0 ? 1 : checked((int)((source.SourceBytes + 65535) / 65536) * 2);
        return currentAuthority.OpenTextAsync(assets, source.ScopePath, source.LinkPath, source.RelativePath,
            checked(source.SourceBytes * 2), reads, intent.MaximumBufferedBytes,
            TimeSpan.FromSeconds(intent.WorkerTimeoutSeconds), options, source, token);
    }
}
