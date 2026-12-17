using System.Text;
using Search.Contracts;

namespace Search.Worker.Filters;

internal sealed record FilterTextExtraction(FilterTextChunk[] Chunks, bool SkippedValues);
internal readonly record struct FilterChunkDescriptor(uint Id, uint BreakType, uint Flags, uint Locale,
    uint SourceId, uint SourceStart, uint SourceLength);

// Native invocation is deliberately separate from parsing/limits. The eventual caller
// must own a restricted process with a wall-clock deadline; cancellation cannot interrupt COM.
internal interface IFilterTextSource
{
    int Initialize();
    int NextChunk(out FilterChunkDescriptor descriptor);
    int ReadText(char[] buffer, out uint length);
}

internal static class FilterTextReader
{
    internal const int EndOfChunks = unchecked((int)0x80041700);
    internal const int NoMoreText = unchecked((int)0x80041701);
    internal const int LastText = 0x00041709;
    internal const int MaximumChunks = 4096;
    internal const int MaximumChunkCharacters = 1024 * 1024;
    internal const int MaximumCharacters = 8 * 1024 * 1024;

    internal static FilterTextExtraction Read(IFilterTextSource source, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        RequireSuccess(source.Initialize(), "初始化");
        var chunks = new List<FilterTextChunk>();
        var identities = new HashSet<uint>();
        var buffer = new char[4096];
        var total = 0; var skippedValues = false;
        for (var index = 0; ; index++)
        {
            token.ThrowIfCancellationRequested();
            var status = source.NextChunk(out var chunk);
            if (status == EndOfChunks) return new(chunks.ToArray(), skippedValues);
            RequireSuccess(status, "分块");
            if (index >= MaximumChunks || chunk.Id == 0 || !identities.Add(chunk.Id) ||
                chunk.BreakType > 4 || chunk.Flags is not (1 or 2 or 6))
                throw new InvalidDataException("IFilter分块身份、类型或数量无效。");
            if (chunk.Flags != 1) { skippedValues = true; continue; }
            var text = new StringBuilder();
            for (var calls = 0; ; calls++)
            {
                token.ThrowIfCancellationRequested();
                if (calls >= MaximumChunkCharacters) throw new InvalidDataException("IFilter文字调用超过预算。");
                status = source.ReadText(buffer, out var length);
                if (length > buffer.Length) throw new InvalidDataException("IFilter返回的文字长度越界。");
                if (status == NoMoreText)
                {
                    if (length != 0) throw new InvalidDataException("IFilter文字结束状态矛盾。");
                    break;
                }
                if (status != 0 && status != LastText) throw Failure("文字", status);
                if (length == 0 && status != LastText) throw new InvalidDataException("IFilter没有推进文字读取。");
                if (length > MaximumChunkCharacters - text.Length || length > MaximumCharacters - total)
                    throw new InvalidDataException("IFilter文字超过预算。");
                text.Append(buffer, 0, (int)length); total += (int)length;
                if (status == LastText) break;
            }
            var value = text.ToString();
            if (!PreviewLayoutContract.WellFormed(value) || value.Contains('\0'))
                throw new InvalidDataException("IFilter返回了无效Unicode文字。");
            // Preserve boundaries verbatim. In particular NO_BREAK is not converted to
            // a newline or a separately matchable region by this reader.
            chunks.Add(new(chunk.Id, chunk.BreakType, chunk.Locale, chunk.SourceId,
                chunk.SourceStart, chunk.SourceLength, value));
        }
    }
    private static void RequireSuccess(int status, string stage)
    { if (status != 0) throw Failure(stage, status); }
    private static IOException Failure(string stage, int status) =>
        new("IFilter" + stage + "失败（0x" + unchecked((uint)status).ToString("X8") + "），不发布局部结果。");
}
