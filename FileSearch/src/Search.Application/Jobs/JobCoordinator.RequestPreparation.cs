using Search.Contracts;
using Search.Engine;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private (ScanRequest Request, CompiledRuleMatcher? Matcher) PrepareRunRequest(
        ScanRequest request, bool requireResolvedSources, CancellationToken cancellationToken = default)
    {
        var frozen = RequestSnapshot.Create(request, cancellationToken);
        ValidateResultScope(frozen.Request, cancellationToken);
        EnsureExecution(frozen.Request);
        if (requireResolvedSources && WordListResolver.HasReferences(frozen.Request))
            throw new ArgumentException("请选择词表后重新开始查找。");
        if (requireResolvedSources && FileHashResolver.HasReferences(frozen.Request))
            throw new ArgumentException("请先读取文件校验来源，再开始查找。");
        EnsureHashReader(frozen.Request);
        return frozen;
    }

    private void EnsureExecution(ScanRequest request)
    {
        if (request.CompressedDocumentMode == CompressedDocumentReadMode.Deep && !reader.SupportsRawDocumentParts)
            throw new NotSupportedException("当前读取组件未声明独立原始部件能力，不能启动Deep。");
        if (request.SearchArchives && (discovery is not IArchiveFileDiscovery || reader is not IArchiveContentReader))
            throw new NotSupportedException("当前扫描组件暂不支持压缩包内文件。");
        if (request.SearchMailAttachments && (discovery is not IMailFileDiscovery || reader is not IMailAttachmentContentReader || request.ResultScope is not null))
            throw new NotSupportedException("当前范围或读取组件暂不支持邮件附件。");
        if (request.SearchArchives && request.ResultScope is not null)
            throw new NotSupportedException("结果范围暂不能检查压缩包内文件。");
        if (request.DeferMatchCounts && (store is not IResultRecheckStore || discovery is not IFileRecheckDiscovery))
            throw new NotSupportedException("按需统计暂不可用，请取消该选项后重试。");
        if (request.Execution is not null && execution is null)
            throw new JobStateException("扫描速度设置暂不可用，无法开始或继续任务。");
        if (request.Execution?.ReadLimitMegabytesPerSecond is not null && execution?.SupportsSourceReadLimits != true)
            throw new ScanCapabilityException("读取速度限制暂不可用，请取消限制后重试。");
        execution?.Validate(ScanExecutionContract.Resolve(request.Execution));
    }
}
