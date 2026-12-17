using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private static PreviewResponse PreviewFileHashes(ResultItem item, PreviewRequest request)
    {
        if (request.ExpectedSourceHash is not null &&
            (!StringComparer.OrdinalIgnoreCase.Equals(request.ExpectedSourceHash, item.SourceHash) || request.ExpectedProvider != item.Provider))
            return new("", request.Offset, false, true, "预览已失效，请重新选择文件。", []);
        // These are durable scan-time values, not a claim that the current source was read again.
        var text = (item.FileHashes is { Length: > 0 } ? "扫描时的校验结果" : "本次未完成文件校验") + Environment.NewLine + string.Join(Environment.NewLine,
            (item.FileHashes ?? []).Select(value => FileHashContract.Label(value.Algorithm) + ": " + value.Value));
        var offset = (int)Math.Min(request.Offset, text.Length);
        var length = Math.Min(request.Characters, text.Length - offset);
        return new(text.Substring(offset, length), request.Offset, offset + length < text.Length, false,
            item.Reason ?? "文件校验不提供正文命中位置。", []);
    }
}
